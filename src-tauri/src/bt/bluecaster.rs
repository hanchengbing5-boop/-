// BlueCaster IPC client for RFCOMM passthrough.
//
// When BlueCaster owns the Bluetooth adapter via WinUSB, Windows' own Bluetooth
// stack cannot see the earbuds. BlueCaster exposes a per-user named pipe
// (`\\.\pipe\bluecaster-<SID>`) with protocol 1 framing (u32 LE length + UTF-8
// JSON) and `"rfcomm"` passthrough (`rfcomm.open` / `rfcomm.send` / `rfcomm.close`
// + `rfcomm_data` / `rfcomm_closed` events).
//
// This module uses overlapped I/O (`FILE_FLAG_OVERLAPPED`) so the reader thread
// and the writer on the session thread can operate concurrently on the same
// named pipe handle without deadlocking.

use std::os::windows::process::CommandExt;
use std::process::Command;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::{Duration, Instant};

use base64::engine::general_purpose::STANDARD as BASE64;
use base64::Engine;
use serde_json::{json, Value};
use windows::core::{Error, HRESULT, PCWSTR, Result};
use windows::Win32::Foundation::{CloseHandle, HANDLE};
use windows::Win32::Storage::FileSystem::{
    CreateFileW, ReadFile, WriteFile, FILE_FLAGS_AND_ATTRIBUTES, FILE_FLAG_OVERLAPPED,
    FILE_SHARE_NONE, OPEN_EXISTING,
};
use windows::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};
use windows::Win32::System::Threading::CreateEventW;

use super::discovery::{is_buds_name, DiscoveredDevice};

const GENERIC_READ_ACCESS: u32 = 0x8000_0000;
const FILE_WRITE_DATA_ACCESS: u32 = 0x0002;
const ERROR_IO_PENDING_CODE: u32 = 997;
const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const MAX_FRAME_BYTES: usize = 4 * 1024 * 1024;
const CLIENT_NAME: &str = concat!("XiaomayEarbudsWin/", env!("CARGO_PKG_VERSION"));

static USER_SID: OnceLock<Option<String>> = OnceLock::new();

fn current_user_sid() -> Option<&'static str> {
    USER_SID
        .get_or_init(|| {
            let output = Command::new("whoami")
                .args(["/user", "/fo", "csv", "/nh"])
                .creation_flags(CREATE_NO_WINDOW)
                .output()
                .ok()?;
            if !output.status.success() {
                return None;
            }
            let text = String::from_utf8_lossy(&output.stdout);
            for part in text.split('"') {
                let trimmed = part.trim();
                if trimmed.starts_with("S-1-") {
                    return Some(trimmed.to_string());
                }
            }
            None
        })
        .as_deref()
}

fn candidate_pipe_names() -> Vec<String> {
    let mut names = Vec::with_capacity(3);
    if let Some(sid) = current_user_sid() {
        names.push(format!(r"\\.\pipe\bluecaster-{sid}"));
    }
    names.push(r"\\.\pipe\bluecaster-service".to_string());
    if let Some(sid) = current_user_sid() {
        names.push(format!(r"\\.\pipe\a2dpwb-{sid}"));
    }
    names
}

pub fn format_mac(address: u64) -> String {
    format!(
        "{:02X}:{:02X}:{:02X}:{:02X}:{:02X}:{:02X}",
        (address >> 40) & 0xFF,
        (address >> 32) & 0xFF,
        (address >> 24) & 0xFF,
        (address >> 16) & 0xFF,
        (address >> 8) & 0xFF,
        address & 0xFF
    )
}

pub fn parse_mac(mac: &str) -> Option<u64> {
    let mut value = 0u64;
    let mut count = 0usize;
    for part in mac.trim().split(':') {
        if part.len() != 2 {
            return None;
        }
        let byte = u8::from_str_radix(part, 16).ok()?;
        value = (value << 8) | u64::from(byte);
        count += 1;
    }
    if count == 6 {
        Some(value)
    } else {
        None
    }
}

struct PipeHandle {
    raw: HANDLE,
    closed: AtomicBool,
}

// Win32 HANDLE opened with FILE_FLAG_OVERLAPPED is safe to use across threads
// when each operation supplies its own OVERLAPPED + event handle.
unsafe impl Send for PipeHandle {}
unsafe impl Sync for PipeHandle {}

impl PipeHandle {
    fn open(name: &str) -> Result<Arc<Self>> {
        let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
        let handle = unsafe {
            CreateFileW(
                PCWSTR(wide.as_ptr()),
                GENERIC_READ_ACCESS | FILE_WRITE_DATA_ACCESS,
                FILE_SHARE_NONE,
                None,
                OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES(FILE_FLAG_OVERLAPPED.0),
                None,
            )?
        };
        Ok(Arc::new(Self {
            raw: handle,
            closed: AtomicBool::new(false),
        }))
    }

    fn cancel_and_close(&self) {
        if !self.closed.swap(true, Ordering::AcqRel) {
            unsafe {
                let _ = CancelIoEx(self.raw, None);
                let _ = CloseHandle(self.raw);
            }
        }
    }

    fn read_exact(&self, buf: &mut [u8]) -> Result<()> {
        let event = unsafe { CreateEventW(None, true, false, PCWSTR::null())? };
        let res = (|| -> Result<()> {
            let mut offset = 0usize;
            while offset < buf.len() {
                let mut ov = OVERLAPPED {
                    hEvent: event,
                    ..Default::default()
                };
                let mut read = 0u32;
                let call = unsafe {
                    ReadFile(
                        self.raw,
                        Some(&mut buf[offset..]),
                        Some(&mut read),
                        Some(&mut ov),
                    )
                };
                let n = match call {
                    Ok(()) => read as usize,
                    Err(e) if e.code() == HRESULT::from_win32(ERROR_IO_PENDING_CODE) => {
                        let mut transferred = 0u32;
                        unsafe {
                            GetOverlappedResult(self.raw, &ov, &mut transferred, true)?;
                        }
                        transferred as usize
                    }
                    Err(e) => return Err(e),
                };
                if n == 0 {
                    return Err(Error::new(HRESULT(-10), "BlueCaster pipe closed"));
                }
                offset += n;
            }
            Ok(())
        })();
        unsafe {
            let _ = CloseHandle(event);
        }
        res
    }

    fn write_all(&self, buf: &[u8]) -> Result<()> {
        let event = unsafe { CreateEventW(None, true, false, PCWSTR::null())? };
        let res = (|| -> Result<()> {
            let mut offset = 0usize;
            while offset < buf.len() {
                let mut ov = OVERLAPPED {
                    hEvent: event,
                    ..Default::default()
                };
                let mut written = 0u32;
                let call = unsafe {
                    WriteFile(
                        self.raw,
                        Some(&buf[offset..]),
                        Some(&mut written),
                        Some(&mut ov),
                    )
                };
                let n = match call {
                    Ok(()) => written as usize,
                    Err(e) if e.code() == HRESULT::from_win32(ERROR_IO_PENDING_CODE) => {
                        let mut transferred = 0u32;
                        unsafe {
                            GetOverlappedResult(self.raw, &ov, &mut transferred, true)?;
                        }
                        transferred as usize
                    }
                    Err(e) => return Err(e),
                };
                if n == 0 {
                    return Err(Error::new(HRESULT(-11), "BlueCaster pipe write returned 0"));
                }
                offset += n;
            }
            Ok(())
        })();
        unsafe {
            let _ = CloseHandle(event);
        }
        res
    }

    fn write_json(&self, value: &Value) -> Result<()> {
        let payload = serde_json::to_vec(value)
            .map_err(|e| Error::new(HRESULT(-12), format!("IPC serialize error: {e}")))?;
        if payload.len() > MAX_FRAME_BYTES {
            return Err(Error::new(HRESULT(-13), "IPC frame exceeds 4 MiB"));
        }
        let mut frame = Vec::with_capacity(4 + payload.len());
        frame.extend_from_slice(&(payload.len() as u32).to_le_bytes());
        frame.extend_from_slice(&payload);
        self.write_all(&frame)
    }

    fn read_json(&self) -> Result<Value> {
        let mut len_buf = [0u8; 4];
        self.read_exact(&mut len_buf)?;
        let len = u32::from_le_bytes(len_buf) as usize;
        if len == 0 || len > MAX_FRAME_BYTES {
            return Err(Error::new(HRESULT(-14), format!("invalid IPC frame size {len}")));
        }
        let mut payload = vec![0u8; len];
        self.read_exact(&mut payload)?;
        serde_json::from_slice(&payload)
            .map_err(|e| Error::new(HRESULT(-15), format!("IPC JSON parse error: {e}")))
    }
}

impl Drop for PipeHandle {
    fn drop(&mut self) {
        self.cancel_and_close();
    }
}

fn connect_and_handshake() -> Result<(Arc<PipeHandle>, Value)> {
    let mut last_err = None;
    let mut pipe = None;
    for name in candidate_pipe_names() {
        match PipeHandle::open(&name) {
            Ok(p) => {
                pipe = Some(p);
                break;
            }
            Err(e) => last_err = Some(e),
        }
    }
    let pipe = match pipe {
        Some(p) => p,
        None => {
            return Err(last_err.unwrap_or_else(|| {
                Error::new(HRESULT(-16), "BlueCaster is not running")
            }));
        }
    };

    pipe.write_json(&json!({
        "type": "hello",
        "protocol": 1,
        "client": CLIENT_NAME,
    }))?;

    let welcome = pipe.read_json()?;
    match welcome.get("type").and_then(Value::as_str) {
        Some("welcome") => {
            let has_rfcomm = welcome
                .get("features")
                .and_then(Value::as_array)
                .is_some_and(|arr| arr.iter().any(|v| v.as_str() == Some("rfcomm")));
            if !has_rfcomm {
                return Err(Error::new(
                    HRESULT(-17),
                    "BlueCaster core does not advertise rfcomm passthrough",
                ));
            }
        }
        Some("reject") => {
            let reason = welcome
                .get("reason")
                .and_then(Value::as_str)
                .unwrap_or("rejected");
            return Err(Error::new(HRESULT(-18), format!("BlueCaster rejected IPC: {reason}")));
        }
        _ => {
            return Err(Error::new(HRESULT(-19), "unexpected BlueCaster handshake reply"));
        }
    }

    // Core sends initial snapshot immediately after welcome.
    let snapshot = loop {
        let msg = pipe.read_json()?;
        if msg.get("type").and_then(Value::as_str) == Some("snapshot") {
            break msg;
        }
    };

    Ok((pipe, snapshot))
}

/// Extract Xiaomi/Redmi earbuds visible in BlueCaster's snapshot.
/// Returns `None` when BlueCaster is not running.
pub fn scan_buds() -> Option<Vec<DiscoveredDevice>> {
    let (pipe, snapshot) = connect_and_handshake().ok()?;
    let state = snapshot.get("state")?;

    // Determine currently streaming device address (if any).
    let streaming_addr = (|| -> Option<String> {
        let stream = state.get("stream")?;
        if stream.get("state")?.as_str()? != "streaming" {
            return None;
        }
        let active_profile = stream.get("profile")?.as_str()?;
        let profiles = state.get("profiles")?.as_array()?;
        for p in profiles {
            if p.get("name").and_then(Value::as_str) == Some(active_profile) {
                return p
                    .get("device_address")
                    .and_then(Value::as_str)
                    .map(|s| s.to_uppercase());
            }
        }
        None
    })();

    let mut found = Vec::new();
    if let Some(devices) = state.get("devices").and_then(Value::as_array) {
        for dev in devices {
            let Some(name) = dev.get("name").and_then(Value::as_str) else {
                continue;
            };
            let Some(addr_str) = dev.get("address").and_then(Value::as_str) else {
                continue;
            };
            if !is_buds_name(name) {
                continue;
            }
            let Some(address) = parse_mac(addr_str) else {
                continue;
            };
            let connected = streaming_addr
                .as_deref()
                .is_some_and(|s| s.eq_ignore_ascii_case(addr_str));
            found.push(DiscoveredDevice {
                name: name.to_string(),
                address,
                connected,
            });
        }
    }

    // Also inspect profiles in case a saved profile wasn't listed under `devices`.
    if let Some(profiles) = state.get("profiles").and_then(Value::as_array) {
        for p in profiles {
            let Some(name) = p.get("device_name").and_then(Value::as_str) else {
                continue;
            };
            let Some(addr_str) = p.get("device_address").and_then(Value::as_str) else {
                continue;
            };
            if !is_buds_name(name) {
                continue;
            }
            let Some(address) = parse_mac(addr_str) else {
                continue;
            };
            if found.iter().any(|d| d.address == address) {
                continue;
            }
            let connected = streaming_addr
                .as_deref()
                .is_some_and(|s| s.eq_ignore_ascii_case(addr_str));
            found.push(DiscoveredDevice {
                name: name.to_string(),
                address,
                connected,
            });
        }
    }

    pipe.cancel_and_close();
    Some(found)
}

/// Active RFCOMM passthrough channel over BlueCaster IPC.
pub struct BlueCasterRfcomm {
    pipe: Arc<PipeHandle>,
    write_lock: Mutex<()>,
    channel_id: u64,
    next_id: AtomicU64,
}

impl BlueCasterRfcomm {
    pub fn send(&self, bytes: &[u8]) -> Result<()> {
        let id = self.next_id.fetch_add(1, Ordering::Relaxed);
        let encoded = BASE64.encode(bytes);
        let _guard = self.write_lock.lock().unwrap();
        self.pipe.write_json(&json!({
            "type": "request",
            "id": id,
            "method": "rfcomm.send",
            "params": {
                "channel_id": self.channel_id,
                "data": encoded,
            }
        }))
    }
}

impl Drop for BlueCasterRfcomm {
    fn drop(&mut self) {
        let id = self.next_id.fetch_add(1, Ordering::Relaxed);
        if let Ok(_guard) = self.write_lock.lock() {
            let _ = self.pipe.write_json(&json!({
                "type": "request",
                "id": id,
                "method": "rfcomm.close",
                "params": {
                    "channel_id": self.channel_id,
                }
            }));
        }
        self.pipe.cancel_and_close();
    }
}

/// Try to open an RFCOMM passthrough channel through BlueCaster for `address`.
/// Returns `Ok(Some((transport, chunk_rx)))` when BlueCaster is streaming this
/// device and opened the RFCOMM channel; returns `Ok(None)` when BlueCaster is
/// not running or the device is not connected through BlueCaster (caller should
/// fall back to Windows native RFCOMM).
pub fn try_open_rfcomm(
    address: u64,
    uuid: &str,
) -> Result<Option<(BlueCasterRfcomm, Receiver<Result<Vec<u8>>>)>> {
    let (pipe, _snapshot) = match connect_and_handshake() {
        Ok(pair) => pair,
        Err(_) => return Ok(None),
    };

    let open_id = 1u64;
    let mac = format_mac(address);
    pipe.write_json(&json!({
        "type": "request",
        "id": open_id,
        "method": "rfcomm.open",
        "params": {
            "address": mac,
            "uuid": uuid,
        }
    }))?;

    // Wait up to 25 s for the matching rfcomm.open response (BlueCaster spec).
    let deadline = Instant::now() + Duration::from_secs(25);
    let channel_id = loop {
        if Instant::now() >= deadline {
            pipe.cancel_and_close();
            return Err(Error::new(HRESULT(-20), "BlueCaster rfcomm.open timed out"));
        }
        let msg = pipe.read_json()?;
        if msg.get("type").and_then(Value::as_str) != Some("response") {
            continue;
        }
        if msg.get("id").and_then(Value::as_u64) != Some(open_id) {
            continue;
        }
        if let Some(err) = msg.get("error").filter(|v| !v.is_null()) {
            let code = err.get("code").and_then(Value::as_str).unwrap_or("unknown");
            pipe.cancel_and_close();
            if code == "rfcomm.not_connected" {
                // Device is not connected in BlueCaster -> fall back to Windows BT.
                return Ok(None);
            }
            return Err(Error::new(
                HRESULT(-21),
                format!("BlueCaster rfcomm.open failed: {code}"),
            ));
        }
        let ch = msg
            .get("result")
            .and_then(|r| r.get("channel_id"))
            .and_then(Value::as_u64)
            .ok_or_else(|| Error::new(HRESULT(-22), "BlueCaster rfcomm.open missing channel_id"))?;
        break ch;
    };

    let (chunk_tx, chunk_rx): (Sender<Result<Vec<u8>>>, Receiver<Result<Vec<u8>>>) =
        mpsc::channel();
    let reader_pipe = Arc::clone(&pipe);
    std::thread::spawn(move || loop {
        match reader_pipe.read_json() {
            Ok(msg) => {
                match msg.get("type").and_then(Value::as_str) {
                    Some("event") => {
                        let Some(ev) = msg.get("event") else {
                            continue;
                        };
                        match ev.get("kind").and_then(Value::as_str) {
                            Some("rfcomm_data") => {
                                let Some(val) = ev.get("value") else {
                                    continue;
                                };
                                if val.get("channel_id").and_then(Value::as_u64) != Some(channel_id)
                                {
                                    continue;
                                }
                                if let Some(b64) = val.get("data").and_then(Value::as_str) {
                                    if let Ok(bytes) = BASE64.decode(b64) {
                                        if chunk_tx.send(Ok(bytes)).is_err() {
                                            break;
                                        }
                                    }
                                }
                            }
                            Some("rfcomm_closed") => {
                                let Some(val) = ev.get("value") else {
                                    continue;
                                };
                                if val.get("channel_id").and_then(Value::as_u64) != Some(channel_id)
                                {
                                    continue;
                                }
                                let reason = val
                                    .get("reason")
                                    .and_then(Value::as_str)
                                    .unwrap_or("closed");
                                let _ = chunk_tx.send(Err(Error::new(
                                    HRESULT(-23),
                                    format!("BlueCaster RFCOMM closed ({reason})"),
                                )));
                                break;
                            }
                            Some("bye") => {
                                let _ = chunk_tx.send(Err(Error::new(
                                    HRESULT(-24),
                                    "BlueCaster core stopped",
                                )));
                                break;
                            }
                            _ => {}
                        }
                    }
                    Some("response") => {
                        // Surface rfcomm.send fatal errors (e.g. rfcomm.no_channel / timeout).
                        if let Some(err) = msg.get("error").filter(|v| !v.is_null()) {
                            let code = err.get("code").and_then(Value::as_str).unwrap_or("");
                            if code == "rfcomm.no_channel" || code == "rfcomm.timeout" {
                                let _ = chunk_tx.send(Err(Error::new(
                                    HRESULT(-25),
                                    format!("BlueCaster RFCOMM send error ({code})"),
                                )));
                                break;
                            }
                        }
                    }
                    _ => {}
                }
            }
            Err(e) => {
                let _ = chunk_tx.send(Err(e));
                break;
            }
        }
    });

    Ok(Some((
        BlueCasterRfcomm {
            pipe,
            write_lock: Mutex::new(()),
            channel_id,
            next_id: AtomicU64::new(2),
        },
        chunk_rx,
    )))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mac_roundtrip() {
        let addr = 0x24B2_31B2_412Eu64;
        assert_eq!(format_mac(addr), "24:B2:31:B2:41:2E");
        assert_eq!(parse_mac("24:B2:31:B2:41:2E"), Some(addr));
        assert_eq!(parse_mac("24:b2:31:b2:41:2e"), Some(addr));
        assert_eq!(parse_mac("invalid"), None);
    }
}
