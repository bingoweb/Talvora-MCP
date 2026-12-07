#![cfg(windows)]

use core::mem::DropGuard;
use serde_json::{Value, json};
use std::{
    env, fs, io,
    path::{Path, PathBuf},
    process::Command,
};

type TestResult = Result<(), Box<dyn std::error::Error>>;

fn remove_folder(path: &Path) -> io::Result<()> {
    match fs::remove_dir_all(path) {
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(()),
        result => result,
    }
}

fn folder(name: &str) -> io::Result<PathBuf> {
    let path = env::temp_dir().join(format!("tur-{}-{name}", std::process::id()));
    remove_folder(&path)?;
    fs::create_dir(&path)?;
    Ok(path)
}

fn request(folder: &Path, executable: &str, args: &[&str]) -> Value {
    json!({
        "Executable": executable,
        "Arguments": args,
        "WorkingDirectory": folder,
        "Environment": {},
        "StandardInputPath": null,
        "CloseStandardInput": true,
        "StandardOutputPath": folder.join("stdout.raw"),
        "StandardErrorPath": folder.join("stderr.raw"),
        "MaximumRawBytes": 1_000_000
    })
}

fn run(folder: &Path, value: &Value) -> Result<Value, Box<dyn std::error::Error>> {
    let path = folder.join("request.json");
    fs::write(&path, serde_json::to_vec(value)?)?;
    let status = Command::new(env!("CARGO_BIN_EXE_talvora-user-runner"))
        .args(["run", "--request"])
        .arg(&path)
        .status()?;
    assert!(status.success(), "runner did not write a result: {status}");
    Ok(serde_json::from_slice(&fs::read(
        folder.join("result.json"),
    )?)?)
}

#[test]
fn request_is_deleted_before_the_child_runs() -> TestResult {
    let root = folder("request")?;
    let _cleanup = DropGuard::new(&root, |path| {
        let _ = remove_folder(path);
    });
    let command = format!(
        "if exist {} (exit /b 9) else (exit /b 0)",
        root.join("request.json").display()
    );
    let result = run(&root, &request(&root, "cmd.exe", &["/d", "/c", &command]))?;
    assert_eq!(result["ExitCode"], 0);
    assert!(!fs::exists(root.join("request.json"))?);
    Ok(())
}

#[test]
fn exit_code_and_raw_output() -> TestResult {
    let root = folder("exit")?;
    let _cleanup = DropGuard::new(&root, |path| {
        let _ = remove_folder(path);
    });
    let result = run(
        &root,
        &request(
            &root,
            "cmd.exe",
            &["/d", "/c", "echo out& echo err 1>&2& exit /b 7"],
        ),
    )?;
    assert_eq!(result["ExitCode"], 7);
    assert_eq!(result["Error"], Value::Null);
    assert_eq!(fs::read(root.join("stdout.raw"))?, b"out\r\n");
    assert_eq!(fs::read(root.join("stderr.raw"))?, b"err \r\n");
    Ok(())
}

#[test]
fn batch_arguments_stay_literal() -> TestResult {
    let root = folder("batch")?;
    let _cleanup = DropGuard::new(&root, |path| {
        let _ = remove_folder(path);
    });
    let batch = root.join("args.cmd");
    fs::write(
        &batch,
        concat!(
            "@echo off\r\n",
            "setlocal DisableDelayedExpansion\r\n",
            "set \"ARG1=%~1\"\r\n",
            "set \"ARG2=%~2\"\r\n",
            "set \"ARG3=%~3\"\r\n",
            "set \"ARG4=%~4\"\r\n",
            "set \"ARG5=%~5\"\r\n",
            "set \"ARG6=%~6\"\r\n",
            "set \"ARG7=%~7\"\r\n",
            "set \"ARG8=%~8\"\r\n",
            "set ARG1\r\n",
            "set ARG2\r\n",
            "set ARG3\r\n",
            "set ARG4\r\n",
            "set ARG5\r\n",
            "set ARG7\r\n",
            "set ARG8\r\n",
        ),
    )?;
    let cases: [([&str; 8], &[&str]); 2] = [
        (
            [
                "alpha beta",
                "a&b",
                "%PATH%",
                "x!y",
                "(z)",
                "",
                r"C:\tail\",
                "a|b",
            ],
            &[
                "ARG1=alpha beta",
                "ARG2=a&b",
                "ARG3=%PATH%",
                "ARG4=x!y",
                "ARG5=(z)",
                r"ARG7=C:\tail\",
                "ARG8=a|b",
            ],
        ),
        (
            [
                "a\"b", "normal", "a<b", "a>b", "a&&b", "six", "seven", "eight",
            ],
            &[
                "ARG1=a\"\"b",
                "ARG2=normal",
                "ARG3=a<b",
                "ARG4=a>b",
                "ARG5=a&&b",
            ],
        ),
    ];
    for (args, expected) in cases {
        let result = run(
            &root,
            &request(&root, batch.to_str().expect("UTF-8 fixture path"), &args),
        )?;
        assert_eq!(result["ExitCode"], 0);
        let stdout = fs::read_to_string(root.join("stdout.raw"))?;
        for line in expected {
            assert!(stdout.contains(line), "missing {line}: {stdout}");
        }
    }
    Ok(())
}

#[test]
fn stdin_file_is_fed_and_deleted() -> TestResult {
    let root = folder("stdin")?;
    let _cleanup = DropGuard::new(&root, |path| {
        let _ = remove_folder(path);
    });
    let input = root.join("stdin.raw");
    let bytes = format!("{}\r\n", "ş".repeat(99)).repeat(1200).into_bytes();
    fs::write(&input, &bytes)?;
    let mut value = request(&root, r"C:\Windows\System32\findstr.exe", &["^"]);
    value["StandardInputPath"] = json!(input);
    let result = run(&root, &value)?;
    assert_eq!(result["ExitCode"], 0);
    assert_eq!(fs::read(root.join("stdout.raw"))?, bytes);
    assert!(!fs::exists(input)?);
    Ok(())
}

#[test]
fn output_cap_counts_dropped_bytes() -> TestResult {
    let root = folder("cap")?;
    let _cleanup = DropGuard::new(&root, |path| {
        let _ = remove_folder(path);
    });
    let command = format!("echo {}", "x".repeat(100));
    let mut value = request(&root, "cmd.exe", &["/d", "/c", &command]);
    value["MaximumRawBytes"] = json!(10);
    let result = run(&root, &value)?;
    assert_eq!(result["ExitCode"], 0);
    assert_eq!(fs::read(root.join("stdout.raw"))?, b"xxxxxxxxxx");
    assert_eq!(result["StandardOutputBytes"], 102);
    assert_eq!(result["StandardOutputBytesDropped"], 92);
    Ok(())
}

#[test]
fn environment_set_and_remove() -> TestResult {
    let root = folder("environment")?;
    let _cleanup = DropGuard::new(&root, |path| {
        let _ = remove_folder(path);
    });
    let mut value = request(&root, "cmd.exe", &["/d", "/c", "set TUR_X"]);
    value["Environment"] = json!({"TUR_X": "1", "TEMP": null});
    let result = run(&root, &value)?;
    assert_eq!(result["ExitCode"], 0);
    assert_eq!(fs::read(root.join("stdout.raw"))?, b"TUR_X=1\r\n");
    value["Arguments"] = json!(["/d", "/c", "if defined TEMP (exit /b 3)"]);
    let result = run(&root, &value)?;
    assert_eq!(result["ExitCode"], 0);
    Ok(())
}

#[test]
fn bad_request_writes_an_error_result() -> TestResult {
    let root = folder("bad")?;
    let _cleanup = DropGuard::new(&root, |path| {
        let _ = remove_folder(path);
    });
    let mut value = request(&root, "cmd.exe", &[]);
    value["UnexpectedField"] = json!(true);
    let result = run(&root, &value)?;
    assert_eq!(result["ExitCode"], 1);
    assert!(
        result["Error"]
            .as_str()
            .is_some_and(|error| error.contains("UnexpectedField"))
    );
    assert!(!fs::exists(root.join("request.json"))?);
    Ok(())
}
