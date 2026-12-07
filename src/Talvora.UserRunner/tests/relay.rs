#![cfg(windows)]

use core::mem::DropGuard;
use serde_json::json;
use std::{
    env, fs,
    process::Command,
    time::{Duration, Instant},
};

#[test]
fn relay_bad_request_exits_1() -> Result<(), Box<dyn std::error::Error>> {
    let root = env::temp_dir().join(format!("tur-relay-bad-{}", std::process::id()));
    fs::create_dir(&root)?;
    let _cleanup = DropGuard::new(&root, |path| {
        let _ = fs::remove_dir_all(path);
    });
    let request = root.join("request.json");
    let exit = root.join("exit.code");
    fs::write(
        &request,
        serde_json::to_vec(&json!({
            "Executable": "cmd.exe",
            "WorkingDirectory": root,
            "Arguments": [],
            "Environment": {},
            "ClearEnvironment": false,
            "StandardInputPipe": "unused-in",
            "StandardOutputPipe": "unused-out",
            "StandardErrorPipe": "unused-err",
            "ChildProcessIdPath": root.join("child.pid"),
            "ExitCodePath": exit,
            "UnexpectedField": true
        }))?,
    )?;
    let start = Instant::now();
    let output = Command::new(env!("CARGO_BIN_EXE_talvora-user-runner"))
        .args(["relay", "--request"])
        .arg(&request)
        .output()?;
    assert_eq!(output.status.code(), Some(1));
    assert_ne!(output.stderr, [] as [u8; 0]);
    assert!(start.elapsed() < Duration::from_secs(5));
    assert!(!fs::exists(exit)?);
    assert!(!fs::exists(request)?);
    Ok(())
}
