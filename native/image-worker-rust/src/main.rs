use std::env;
use std::fs::File;
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::process::ExitCode;

mod images;
mod models;
mod pdf;
mod readers;
mod technical;

const START_MARKER: &str = "QuickPreview-job-ready";
const GENERIC_ERROR: &str = "Не удалось прочитать файл предпросмотра. Файл может быть повреждён или использовать неподдерживаемую версию формата.";

#[derive(Debug)]
pub(crate) enum WorkerError {
    Invalid(&'static str),
    Unsupported(&'static str),
    Io(io::Error),
    Windows(windows::core::Error),
}
impl From<io::Error> for WorkerError {
    fn from(error: io::Error) -> Self {
        Self::Io(error)
    }
}
impl From<windows::core::Error> for WorkerError {
    fn from(error: windows::core::Error) -> Self {
        Self::Windows(error)
    }
}
impl From<serde_json::Error> for WorkerError {
    fn from(_: serde_json::Error) -> Self {
        Self::Invalid("Не удалось прочитать данные предпросмотра.")
    }
}
pub(crate) type Result<T> = std::result::Result<T, WorkerError>;

pub(crate) fn write_payload<T: serde::Serialize>(directory: &Path, payload: &T) -> Result<()> {
    let data = serde_json::to_vec(payload)?;
    if data.len() > 16 * 1024 * 1024 {
        return Err(WorkerError::Invalid(
            "Данные предпросмотра превышают допустимый размер.",
        ));
    }
    let mut output = File::create(directory.join("payload.json"))?;
    output.write_all(&data)?;
    Ok(())
}

// Only failures to activate the Windows runtime allow an alternative PDF
// renderer. An unreadable file, access denial or a limit is never retried.
fn infrastructure_failure(code: u32) -> bool {
    matches!(
        code,
        0x8004_0154 // REGDB_E_CLASSNOTREG
        | 0x8004_01f0 // CO_E_NOTINITIALIZED
        | 0x8007_007e // HRESULT_FROM_WIN32(ERROR_MOD_NOT_FOUND)
        | 0x8007_007f // HRESULT_FROM_WIN32(ERROR_PROC_NOT_FOUND)
        | 0x8001_0106 // RPC_E_CHANGED_MODE
    )
}

fn main() -> ExitCode {
    let arguments: Vec<_> = env::args_os().skip(1).collect();
    if arguments.len() == 1 && arguments[0] == "--capabilities" {
        println!(
            "{}",
            serde_json::json!({"ProtocolVersion":1,"Kinds":["native-image","image","pdf","archive","office","spreadsheet","document","text","source","table","technical","model"],"FallbackOnUnsupported":true})
        );
        return ExitCode::SUCCESS;
    }
    if arguments.len() != 4 || arguments[0] != "--preview-worker-contained" {
        return ExitCode::from(2);
    }
    let Some(kind) = arguments[1].to_str() else {
        return ExitCode::from(2);
    };
    let mut marker = String::new();
    // Parent applies CPU/memory/lifetime limits before any input/COM operation.
    if io::stdin().read_line(&mut marker).is_err()
        || marker.trim_end_matches(['\r', '\n']) != START_MARKER
    {
        return ExitCode::from(2);
    }
    let path = PathBuf::from(&arguments[2]);
    let directory = PathBuf::from(&arguments[3]);
    if !directory.is_dir() {
        return ExitCode::from(2);
    }
    let mut shared_pixels = false;
    let result = match kind {
        "native-image" | "image" => images::render(kind, &path, &directory, &mut shared_pixels),
        "pdf" => pdf::render(&path, &directory),
        "model" => models::render(kind, &path, &directory),
        "technical" => technical::render(kind, &path, &directory),
        "archive" | "office" | "spreadsheet" | "document" | "text" | "source" | "table" => {
            readers::render(kind, &path, &directory)
        }
        _ => Err(WorkerError::Unsupported(
            "Этот обработчик ещё не поддерживается Rust-модулем.",
        )),
    };
    let infrastructure = matches!(&result, Err(WorkerError::Windows(error))
        if infrastructure_failure(error.code().0 as u32));
    let (success, summary, error, unsupported) = match result {
        Ok(summary) => (true, summary, None, false),
        Err(WorkerError::Invalid(message)) => {
            (false, String::new(), Some(message.to_owned()), false)
        }
        Err(WorkerError::Unsupported(message)) => {
            (false, String::new(), Some(message.to_owned()), true)
        }
        Err(WorkerError::Io(error)) => {
            let _ = error.kind();
            (false, String::new(), Some(GENERIC_ERROR.to_owned()), false)
        }
        Err(WorkerError::Windows(_)) => {
            (false, String::new(), Some(GENERIC_ERROR.to_owned()), false)
        }
    };
    let response = serde_json::json!({
        "Success": success, "Summary": summary, "Error": error, "Unsupported": unsupported,
        "InfrastructureFailure": infrastructure, "ProtocolVersion": 1, "Kind": kind,
        "SharedPixels": shared_pixels
    });
    match File::create(directory.join("result.json"))
        .and_then(|mut output| output.write_all(response.to_string().as_bytes()))
    {
        Ok(()) if success => ExitCode::SUCCESS,
        Ok(()) => ExitCode::from(1),
        Err(_) => ExitCode::from(2),
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn only_activation_failures_are_recoverable() {
        for code in [0x8004_0154, 0x8004_01f0, 0x8007_007e, 0x8001_0106] {
            assert!(super::infrastructure_failure(code));
        }
        // Access denied, out of memory, file not found, invalid data, unknown.
        for code in [
            0x8007_0005,
            0x8007_000e,
            0x8007_0002,
            0x8007_000d,
            0x8000_4005,
        ] {
            assert!(!super::infrastructure_failure(code));
        }
    }
}
