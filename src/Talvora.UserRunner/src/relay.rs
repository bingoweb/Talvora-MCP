use crate::{RunError, prepare_command};
use serde::Deserialize;
use std::{
    collections::BTreeMap,
    fs::{self, File, OpenOptions},
    io::{self, Read, Write},
    path::{Path, PathBuf},
    process::Stdio,
    sync::mpsc,
    thread,
    time::{Duration, Instant},
};

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct Request {
    executable: String,
    working_directory: String,
    arguments: Vec<String>,
    environment: BTreeMap<String, Option<String>>,
    clear_environment: bool,
    standard_input_pipe: String,
    standard_output_pipe: String,
    standard_error_pipe: String,
    child_process_id_path: PathBuf,
    exit_code_path: PathBuf,
}

fn open_pipe(name: &str, read: bool) -> io::Result<File> {
    let path = format!(r"\\.\pipe\{name}");
    let started = Instant::now();
    loop {
        match OpenOptions::new().read(read).write(!read).open(&path) {
            Ok(pipe) => return Ok(pipe),
            Err(error)
                if (error.kind() == io::ErrorKind::NotFound
                    || error.raw_os_error() == Some(231))
                    && started.elapsed() < Duration::from_secs(15) =>
            {
                thread::sleep(Duration::from_millis(100));
            }
            Err(_) => return Err(io::Error::other(format!("pipe not available: {name}"))),
        }
    }
}

fn forward_output(
    mut source: impl Read + Send + 'static,
    mut pipe: File,
    finished: mpsc::Sender<()>,
) {
    thread::spawn(move || {
        let mut connected = true;
        let mut buffer = [0_u8; 8192];
        while let Ok(size) = source.read(&mut buffer) {
            if size == 0 {
                break;
            }
            if connected && pipe.write_all(&buffer[..size]).is_err() {
                connected = false;
            }
        }
        if connected {
            let _ = pipe.flush();
        }
        drop(pipe);
        let _ = finished.send(());
    });
}

fn run_child(request: &Request) -> Result<i32, RunError> {
    let mut input = open_pipe(&request.standard_input_pipe, true)?;
    let output = open_pipe(&request.standard_output_pipe, false)?;
    let mut error = open_pipe(&request.standard_error_pipe, false)?;
    let child = (|| {
        let mut prepared = prepare_command(
            &request.executable,
            &request.working_directory,
            &request.arguments,
            &request.environment,
            request.clear_environment,
        )?;
        let child = prepared.command.stdin(Stdio::piped()).spawn()?;
        Ok::<_, RunError>((prepared, child))
    })();
    let (_prepared, mut child) = match child {
        Ok(child) => child,
        Err(failure) => {
            let _ = writeln!(error, "{failure}");
            return Ok(1);
        }
    };
    fs::write(&request.child_process_id_path, child.id().to_string())?;
    let mut stdin = child.stdin.take().expect("stdin is piped");
    thread::spawn(move || {
        let _ = io::copy(&mut input, &mut stdin);
    });
    let (sender, receiver) = mpsc::channel();
    forward_output(
        child.stdout.take().expect("stdout is piped"),
        output,
        sender.clone(),
    );
    forward_output(child.stderr.take().expect("stderr is piped"), error, sender);
    let status = child.wait()?;
    let started = Instant::now();
    for _ in 0..2 {
        let remaining = Duration::from_secs(5).saturating_sub(started.elapsed());
        if receiver.recv_timeout(remaining).is_err() {
            break;
        }
    }
    Ok(status.code().unwrap_or(1))
}

pub(crate) fn run(path: &Path) -> i32 {
    let request = (|| {
        let bytes = fs::read(path)?;
        fs::remove_file(path)?;
        Ok::<Request, RunError>(serde_json::from_slice(&bytes)?)
    })();
    let request = match request {
        Ok(request) => request,
        Err(error) => {
            eprintln!("{error}");
            return 1;
        }
    };
    let code = match run_child(&request) {
        Ok(code) => code,
        Err(error) => {
            eprintln!("{error}");
            1
        }
    };
    match fs::write(&request.exit_code_path, code.to_string()) {
        Ok(()) => code,
        Err(error) => {
            eprintln!("{error}");
            1
        }
    }
}
