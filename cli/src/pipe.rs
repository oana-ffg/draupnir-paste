use std::io;
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_PIPE_BUSY};

/// Retry only opening the handle. A single-instance server can be busy or
/// briefly absent between clients. WaitNamedPipe returns immediately if absent.
pub fn open_until<T>(deadline: Instant, mut open: impl FnMut() -> io::Result<T>) -> io::Result<T> {
    let mut delay = Duration::from_millis(10);
    while Instant::now() < deadline {
        match open() {
            Err(e)
                if matches!(
                    e.raw_os_error().map(|n| n as u32),
                    Some(ERROR_PIPE_BUSY | ERROR_FILE_NOT_FOUND)
                ) =>
            {
                std::thread::sleep(delay.min(deadline.saturating_duration_since(Instant::now())));
                delay = (delay * 2).min(Duration::from_millis(100));
            }
            result => return result,
        }
    }
    Err(io::Error::new(
        io::ErrorKind::TimedOut,
        "Draupnir pipe unavailable",
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows_sys::Win32::Foundation::ERROR_ACCESS_DENIED;

    #[test]
    fn survives_a_busy_pipe_and_a_gap_between_instances() {
        let mut results = [
            Err(io::Error::from_raw_os_error(ERROR_PIPE_BUSY as i32)),
            Err(io::Error::from_raw_os_error(ERROR_FILE_NOT_FOUND as i32)),
            Ok(42),
        ]
        .into_iter();
        let handle = open_until(Instant::now() + Duration::from_secs(5), || {
            results.next().unwrap()
        })
        .unwrap();
        assert_eq!(handle, 42);
    }

    #[test]
    fn refuses_access_errors_without_retrying() {
        let mut attempts = 0;
        let error = open_until::<()>(Instant::now() + Duration::from_secs(5), || {
            attempts += 1;
            Err(io::Error::from_raw_os_error(ERROR_ACCESS_DENIED as i32))
        })
        .unwrap_err();
        assert_eq!(attempts, 1);
        assert_eq!(error.raw_os_error(), Some(ERROR_ACCESS_DENIED as i32));
    }

    #[test]
    fn a_busy_pipe_cannot_renew_the_deadline() {
        let error = open_until::<()>(Instant::now() + Duration::from_millis(15), || {
            Err(io::Error::from_raw_os_error(ERROR_PIPE_BUSY as i32))
        })
        .unwrap_err();
        assert_eq!(error.kind(), io::ErrorKind::TimedOut);
    }
}
