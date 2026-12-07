mod relay;

use serde::{Deserialize, Serialize};
use std::{
    collections::BTreeMap,
    env,
    fmt::Write as _,
    fs::{self, File, OpenOptions},
    io::{self, Read, Write as _},
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::{Command, ExitCode, Stdio},
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering},
        mpsc,
    },
    thread,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct Request {
    executable: String,
    arguments: Vec<String>,
    working_directory: String,
    environment: BTreeMap<String, Option<String>>,
    standard_input_path: Option<PathBuf>,
    close_standard_input: bool,
    standard_output_path: PathBuf,
    standard_error_path: PathBuf,
    maximum_raw_bytes: u64,
}

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
struct RunResult {
    exit_code: i32,
    error: Option<String>,
    elapsed_milliseconds: u64,
    standard_output_bytes: u64,
    standard_error_bytes: u64,
    standard_output_bytes_dropped: u64,
    standard_error_bytes_dropped: u64,
}

#[derive(Default)]
struct StreamCounts {
    read: AtomicU64,
    dropped: AtomicU64,
}

type RunError = Box<dyn std::error::Error>;

fn batch_id() -> Result<String, RunError> {
    let nanos = SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    Ok(format!("{:08x}{nanos:024x}", std::process::id()))
}

struct PreparedCommand {
    command: Command,
    batch_path: Option<PathBuf>,
}

impl Drop for PreparedCommand {
    fn drop(&mut self) {
        if let Some(path) = &self.batch_path {
            let _ = fs::remove_file(path);
        }
    }
}

fn prepare_command(
    executable: &str,
    working_directory: &str,
    arguments: &[String],
    environment: &BTreeMap<String, Option<String>>,
    clear_environment: bool,
) -> Result<PreparedCommand, RunError> {
    let batch = if Path::new(executable)
        .extension()
        .is_some_and(|ext| ext.eq_ignore_ascii_case("cmd") || ext.eq_ignore_ascii_case("bat"))
    {
        let id = batch_id()?;
        let path = env::temp_dir().join(format!("talvora-run-{id}.cmd"));
        Some((id, path))
    } else {
        None
    };
    let command = if batch.is_some() {
        let root =
            env::var_os("SystemRoot").ok_or_else(|| io::Error::other("SystemRoot is missing."))?;
        Command::new(PathBuf::from(root).join("System32").join("cmd.exe"))
    } else {
        Command::new(executable)
    };
    let mut prepared = PreparedCommand {
        command,
        batch_path: batch.as_ref().map(|(_, path)| path.clone()),
    };
    let command = &mut prepared.command;
    if clear_environment {
        command.env_clear();
    }
    for (key, value) in environment {
        if let Some(value) = value {
            command.env(key, value);
        } else {
            command.env_remove(key);
        }
    }
    if let Some((id, path)) = batch {
        let mut wrapper =
            format!("@echo off\r\nsetlocal EnableDelayedExpansion\r\n\"!TALVORA_{id}_SCRIPT!\"");
        for (index, _) in arguments.iter().enumerate() {
            write!(wrapper, " \"!TALVORA_{id}_ARG_{index}!\"")?;
        }
        wrapper.push_str("\r\n");
        fs::write(&path, wrapper)?;
        command.raw_arg(format!("/d /v:on /s /c \"\"{}\"\"", path.display()));
        command.env(format!("TALVORA_{id}_SCRIPT"), executable);
        for (index, argument) in arguments.iter().enumerate() {
            command.env(
                format!("TALVORA_{id}_ARG_{index}"),
                argument.replace('"', "\"\""),
            );
        }
    } else {
        command.args(arguments);
    }
    command
        .current_dir(working_directory)
        .creation_flags(0x0800_0000)
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    Ok(prepared)
}

fn copy_output(
    mut reader: impl Read + Send + 'static,
    path: PathBuf,
    cap: u64,
    counts: Arc<StreamCounts>,
    finished: mpsc::Sender<io::Result<()>>,
) {
    thread::spawn(move || {
        let result = (|| -> io::Result<()> {
            let mut file = OpenOptions::new().append(true).open(path)?;
            let mut buffer = [0_u8; 8192];
            loop {
                let size = reader.read(&mut buffer)?;
                if size == 0 {
                    return Ok(());
                }
                let bytes = u64::try_from(size).expect("chunk fits in u64");
                let previous = counts.read.fetch_add(bytes, Ordering::Relaxed);
                let kept = cap.saturating_sub(previous).min(bytes);
                counts.dropped.fetch_add(bytes - kept, Ordering::Relaxed);
                let kept = usize::try_from(kept).expect("kept bytes fit in the read chunk");
                file.write_all(&buffer[..kept])?;
            }
        })();
        let _ = finished.send(result);
    });
}

fn wait_for_outputs(finished: &mpsc::Receiver<io::Result<()>>) -> io::Result<()> {
    let start = Instant::now();
    let mut failure = None;
    for _ in 0..2 {
        let remaining = Duration::from_secs(5).saturating_sub(start.elapsed());
        match finished.recv_timeout(remaining) {
            Ok(Ok(())) => {}
            Ok(Err(error)) => {
                failure.get_or_insert(error);
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {
                return Err(io::Error::other(
                    "Interactive process output pipes did not close after process exit.",
                ));
            }
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                return Err(io::Error::other(
                    "Interactive process output copy thread ended without a result.",
                ));
            }
        }
    }
    failure.map_or(Ok(()), Err)
}

fn run_request(
    path: &Path,
    stdout_counts: &Arc<StreamCounts>,
    stderr_counts: &Arc<StreamCounts>,
) -> Result<i32, RunError> {
    let bytes = fs::read(path)?;
    fs::remove_file(path)?;
    let request: Request = serde_json::from_slice(&bytes)?;
    File::create(&request.standard_output_path)?;
    File::create(&request.standard_error_path)?;

    let mut prepared = prepare_command(
        &request.executable,
        &request.working_directory,
        &request.arguments,
        &request.environment,
        false,
    )?;
    let command = &mut prepared.command;

    let input = if let Some(path) = &request.standard_input_path {
        let bytes = fs::read(path)?;
        fs::remove_file(path)?;
        command.stdin(Stdio::piped());
        Some(bytes)
    } else {
        command.stdin(if request.close_standard_input {
            Stdio::null()
        } else {
            Stdio::inherit()
        });
        None
    };
    let mut child = command.spawn()?;
    if let Some(bytes) = input
        && let Some(mut stdin) = child.stdin.take()
    {
        thread::spawn(move || {
            let _ = stdin.write_all(&bytes);
        });
    }
    let (sender, receiver) = mpsc::channel();
    copy_output(
        child.stdout.take().expect("stdout is piped"),
        request.standard_output_path,
        request.maximum_raw_bytes,
        Arc::clone(stdout_counts),
        sender.clone(),
    );
    copy_output(
        child.stderr.take().expect("stderr is piped"),
        request.standard_error_path,
        request.maximum_raw_bytes,
        Arc::clone(stderr_counts),
        sender,
    );
    let status = child.wait()?;
    wait_for_outputs(&receiver)?;
    Ok(status.code().unwrap_or(1))
}

fn write_result(request_path: &Path, result: &RunResult) -> Result<(), RunError> {
    let folder = request_path.parent().unwrap_or_else(|| Path::new("."));
    let temporary = folder.join("result.json.tmp");
    fs::write(&temporary, serde_json::to_vec(result)?)?;
    fs::rename(temporary, folder.join("result.json"))?;
    Ok(())
}

fn main() -> ExitCode {
    let started = Instant::now();
    let args: Vec<_> = env::args_os().skip(1).collect();
    if args.len() != 3 || (args[0] != "run" && args[0] != "relay") || args[1] != "--request" {
        eprintln!("usage: talvora-user-runner run|relay --request <path>");
        return ExitCode::from(2);
    }
    let request_path = Path::new(&args[2]);
    if args[0] == "relay" {
        std::process::exit(relay::run(request_path));
    }
    let stdout_counts = Arc::new(StreamCounts::default());
    let stderr_counts = Arc::new(StreamCounts::default());
    let (exit_code, error) = match run_request(request_path, &stdout_counts, &stderr_counts) {
        Ok(code) => (code, None),
        Err(error) => (1, Some(error.to_string())),
    };
    let result = RunResult {
        exit_code,
        error,
        elapsed_milliseconds: u64::try_from(started.elapsed().as_millis()).unwrap_or(u64::MAX),
        standard_output_bytes: stdout_counts.read.load(Ordering::Relaxed),
        standard_error_bytes: stderr_counts.read.load(Ordering::Relaxed),
        standard_output_bytes_dropped: stdout_counts.dropped.load(Ordering::Relaxed),
        standard_error_bytes_dropped: stderr_counts.dropped.load(Ordering::Relaxed),
    };
    match write_result(request_path, &result) {
        Ok(()) => ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("{error}");
            ExitCode::FAILURE
        }
    }
}
