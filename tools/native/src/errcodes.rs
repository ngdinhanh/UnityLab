// Native Rust port of tools/errcodes.mjs — single source of truth for error classification and `next:` guidance.

use crate::json::JsonValue;

pub fn is_read_only_cmd(cmd: &str) -> bool {
    matches!(
        cmd,
        "status"
            | "logs"
            | "tree"
            | "get"
            | "check"
            | "ui"
            | "hit"
            | "spy"
            | "probe"
            | "refs"
            | "usage"
            | "errors"
            | "queue"
            | "who"
            | "help"
            | "list"
            | "hotstats"
            | "code"
            | "spatial"
            | "recorder"
            | "overview"
    )
}

#[derive(Debug, Clone)]
#[allow(dead_code)]
pub struct ErrorInfo {
    pub code: &'static str,
    pub phase: &'static str,
    pub executed: &'static str,
    pub retryable: bool,
    pub safe_to_retry: bool,
    pub next: Vec<String>,
}

impl ErrorInfo {
    pub fn to_json(&self, error_msg: &str) -> JsonValue {
        JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("error", JsonValue::Str(error_msg.to_string())),
            ("code", JsonValue::Str(self.code.to_string())),
            ("phase", JsonValue::Str(self.phase.to_string())),
            ("executed", JsonValue::Str(self.executed.to_string())),
            ("retryable", JsonValue::Bool(self.retryable)),
            ("safeToRetry", JsonValue::Bool(self.safe_to_retry)),
            (
                "next",
                JsonValue::Array(self.next.iter().map(|s| JsonValue::Str(s.clone())).collect()),
            ),
        ])
    }
}

const CLI: &str = "node <UnityLab>/tools/unitylab.mjs";

fn ci_contains(hay: &str, needle: &str) -> bool {
    hay.to_ascii_lowercase().contains(&needle.to_ascii_lowercase())
}

fn contains_cs_error_code(msg: &str) -> bool {
    let bytes = msg.as_bytes();
    let lower = msg.to_ascii_lowercase();
    let mut start = 0usize;
    while let Some(pos) = lower[start..].find("error cs") {
        let idx = start + pos + "error cs".len();
        if idx + 4 <= bytes.len() && bytes[idx..idx + 4].iter().all(|b| b.is_ascii_digit()) {
            return true;
        }
        start += pos + 1;
    }
    false
}

fn matches_resume_refused(msg: &str) -> bool {
    let lower = msg.to_ascii_lowercase();
    if let Some(pos) = lower.find("cannot resume from step ") {
        let rest = &lower[pos + "cannot resume from step ".len()..];
        return rest.as_bytes().first().map(|b| b.is_ascii_digit()).unwrap_or(false);
    }
    false
}

fn matches_edit_input(msg: &str) -> bool {
    let lower = msg.to_ascii_lowercase();
    if lower.contains("unknown op")
        || lower.contains("unknown preset")
        || lower.contains("matches several types")
        || lower.contains("path of the new object required")
    {
        return true;
    }
    if let Some(pos) = lower.find("no component ") {
        let rest = &lower[pos + "no component ".len()..];
        if !rest.is_empty() && !rest.starts_with(char::is_whitespace) {
            return true;
        }
    }
    if let Some(pos) = lower.find("no property ") {
        let rest = &lower[pos + "no property ".len()..];
        if rest.contains(" in") {
            return true;
        }
    }
    false
}

fn matches_assert_failed(msg: &str) -> bool {
    let lower = msg.to_ascii_lowercase();
    if let Some(pos) = lower.find("expected \"") {
        let rest = &lower[pos + "expected \"".len()..];
        if rest.contains("\", got") {
            return true;
        }
    }
    if let Some(pos) = lower.find("· expected ") {
        let rest = &lower[pos + "· expected ".len()..];
        if rest.contains(" got ") {
            return true;
        }
    }
    false
}

fn matches_worker_readonly(msg: &str) -> bool {
    let lower = msg.to_ascii_lowercase();
    if let Some(pos) = lower.find("is a worker of ") {
        return lower[pos..].contains("would write into the game");
    }
    false
}

fn adapt_next_for_mcp(step: &str) -> String {
    let mut s = step.to_string();
    s = s.replace(
        "node <UnityLab>/tools/unitylab.mjs help edit",
        "read MCP resource unity://help/edit",
    );
    s = s.replace(
        "node <UnityLab>/tools/unitylab.mjs help <command>",
        "read MCP resource unity://help/edit or unity://help/scenario",
    );
    s = s.replace(
        "node <UnityLab>/tools/unitylab.mjs release --game <project>",
        "call unity_queue {action: \"release\"}",
    );
    s = s.replace(
        "node <UnityLab>/tools/unitylab.mjs release",
        "call unity_queue {action: \"release\"}",
    );
    s = s.replace("node <UnityLab>/tools/unitylab.mjs get <path>", "call unity_get");
    s = s.replace("node <UnityLab>/tools/unitylab.mjs get", "call unity_get");
    for c in ["status", "up", "dialog", "queue"] {
        s = s.replace(
            &format!("node <UnityLab>/tools/unitylab.mjs {c} --game <project>"),
            &format!("call unity_{c}"),
        );
        s = s.replace(
            &format!("node <UnityLab>/tools/unitylab.mjs {c}"),
            &format!("call unity_{c}"),
        );
    }
    s = s.replace("compile --restart-play", "unity_compile {restartPlay: true}");
    s
}

struct CatalogEntry {
    code: &'static str,
    phase: &'static str,
    executed: &'static str,
    retryable: bool,
    next: Vec<String>,
}

fn match_catalog(msg: &str) -> Option<CatalogEntry> {
    if ci_contains(msg, "paused unitylab commands") {
        return Some(CatalogEntry {
            code: "USER_PAUSED",
            phase: "queue",
            executed: "no",
            retryable: false,
            next: vec!["do not retry: ask the user to resume (Tools > UnityLab > Pause AI commands)".into()],
        });
    }
    if ci_contains(msg, "license check failed")
        || ci_contains(msg, "license required")
        || ci_contains(msg, "license invalid")
        || ci_contains(msg, "license expired")
        || ci_contains(msg, "unitylab license")
    {
        return Some(CatalogEntry {
            code: "LICENSE",
            phase: "connect",
            executed: "no",
            retryable: false,
            next: vec!["show the message to the user as is; do not edit license files".into()],
        });
    }
    if ci_contains(msg, "has never run the bridge")
        || ci_contains(msg, "has never run the unitylab bridge")
        || ci_contains(msg, "bridge is not installed")
        || ci_contains(msg, "game chưa cài bridge")
    {
        return Some(CatalogEntry {
            code: "BRIDGE_MISSING",
            phase: "connect",
            executed: "no",
            retryable: true,
            next: vec![
                format!("{CLI} install --game <project>"),
                format!("{CLI} up --game <project>"),
            ],
        });
    }
    if ci_contains(msg, "timed out waiting for unity to open") {
        return Some(CatalogEntry {
            code: "UNITY_OPEN_TIMEOUT",
            phase: "connect",
            executed: "no",
            retryable: true,
            next: vec!["first import of a large project can take 10+ minutes: run up again with --timeout 1800, or wait and retry".into()],
        });
    }
    if ci_contains(msg, "unity is not running")
        || ci_contains(msg, "no longer running for this project")
        || ci_contains(msg, "unity exited before the bridge was ready")
    {
        return Some(CatalogEntry {
            code: "UNITY_NOT_RUNNING",
            phase: "connect",
            executed: "unknown",
            retryable: true,
            next: vec![
                "read Library/UnityLab/unity-batch.log for the cause (compile error on startup, license, project open elsewhere)".into(),
                format!("{CLI} up --game <project>"),
            ],
        });
    }
    if ci_contains(msg, "blocked by a modal dialog") || ci_contains(msg, "is showing a dialog") {
        return Some(CatalogEntry {
            code: "MODAL_DIALOG",
            phase: "run",
            executed: "unknown",
            retryable: true,
            next: vec![
                format!("{CLI} dialog (read the dialog text)"),
                "harmless notice: dialog --press OK; anything about the user's work (save, discard, Safe Mode): ask the user".into(),
            ],
        });
    }
    if ci_contains(msg, "deferring script compilation until play stops")
        || ci_contains(msg, "deferred this compile until play stops")
    {
        return Some(CatalogEntry {
            code: "PLAY_DEFERS_COMPILE",
            phase: "compile",
            executed: "no",
            retryable: true,
            next: vec![
                "stop Play, then run the same command again".into(),
                "or compile --restart-play (loses the Play state)".into(),
            ],
        });
    }
    if ci_contains(msg, "reverting this needs a domain reload") {
        return Some(CatalogEntry {
            code: "RELOAD_NEEDS_STOP",
            phase: "compile",
            executed: "no",
            retryable: true,
            next: vec!["stop Play, then compile again (or compile --restart-play)".into()],
        });
    }
    if ci_contains(msg, "main thread has not ticked")
        || ci_contains(msg, "made no progress for")
        || ci_contains(msg, "compile stalled")
        || ci_contains(msg, "port stayed closed")
    {
        return Some(CatalogEntry {
            code: "EDITOR_STALLED",
            phase: "run",
            executed: "unknown",
            retryable: true,
            next: vec![
                "read the \"Unity log tail\" above: importing assets -> wait and run the command again".into(),
                "a blocking loop in Awake / OnEnable / [InitializeOnLoad] or a hung plugin: fix it, then down + up".into(),
            ],
        });
    }
    if ci_contains(msg, "is busy (--no-wait)") {
        return Some(CatalogEntry {
            code: "BUSY",
            phase: "queue",
            executed: "no",
            retryable: true,
            next: vec![
                "run the same command without --no-wait to wait in the queue".into(),
                "or do read-only work first (tree, get, logs, eval) and retry".into(),
            ],
        });
    }
    if matches_resume_refused(msg) {
        return Some(CatalogEntry {
            code: "RESUME_REFUSED",
            phase: "queue",
            executed: "no",
            retryable: true,
            next: vec![
                "same task: pass --as <the session that kept Play open>".into(),
                "otherwise run the scenario from step 1 without --from".into(),
            ],
        });
    }
    if ci_contains(msg, "not in play mode") {
        return Some(CatalogEntry {
            code: "NOT_PLAYING",
            phase: "run",
            executed: "no",
            retryable: true,
            next: vec!["add a {\"play\": \"<scene>\"} step before it (scenario), or run play first".into()],
        });
    }
    if ci_contains(msg, "not from your changes") {
        return Some(CatalogEntry {
            code: "FOREIGN_COMPILE_ERROR",
            phase: "compile",
            executed: "no",
            retryable: true,
            next: vec![
                "the broken file belongs to another AI session: do not edit it unless asked".into(),
                "eval / tree / get / logs still work on the loaded code; wait for that session or ask the user".into(),
            ],
        });
    }
    if ci_contains(msg, "compile error")
        || contains_cs_error_code(msg)
        || ci_contains(msg, "does not compile")
    {
        return Some(CatalogEntry {
            code: "COMPILE_ERROR",
            phase: "compile",
            executed: "no",
            retryable: false,
            next: vec!["fix the code at file(line,col) shown above, then run the same command again".into()],
        });
    }
    if ci_contains(msg, "already used for a different command") {
        return Some(CatalogEntry {
            code: "REQUEST_CONFLICT",
            phase: "connect",
            executed: "no",
            retryable: false,
            next: vec!["a client bug reused a request id: run the command again (a new id is generated)".into()],
        });
    }
    if matches_edit_input(msg) {
        return Some(CatalogEntry {
            code: "EDIT_INPUT",
            phase: "input",
            executed: "no",
            retryable: false,
            next: vec![
                format!("read the real names with {CLI} get <path> (properties) or tree (objects)"),
                format!("{CLI} help edit (every op with parameters and examples)"),
            ],
        });
    }
    if matches_worker_readonly(msg) {
        return Some(CatalogEntry {
            code: "WORKER_READONLY",
            phase: "input",
            executed: "no",
            retryable: false,
            next: vec!["make the change in the main project, or pass save: false to try it in memory only".into()],
        });
    }
    if ci_contains(msg, "has no lab yet") {
        return Some(CatalogEntry {
            code: "LAB_MISSING",
            phase: "connect",
            executed: "no",
            retryable: false,
            next: vec!["ask the user before creating a lab (copies Library, needs the main Editor closed): lab create --game <project>".into()],
        });
    }
    if matches_assert_failed(msg) {
        return Some(CatalogEntry {
            code: "ASSERT_FAILED",
            phase: "verify",
            executed: "yes",
            retryable: false,
            next: vec!["not a tool error: the game returned a different value; read it, fix the game code, run the scenario again".into()],
        });
    }
    if ci_contains(msg, "code required: eval")
        || ci_contains(msg, "scenario file not found")
        || ci_contains(msg, "need --ops")
        || ci_contains(msg, "usage:")
        || ci_contains(msg, "is not a unity project")
    {
        return Some(CatalogEntry {
            code: "USAGE",
            phase: "input",
            executed: "no",
            retryable: false,
            next: vec![format!("{CLI} help <command>")],
        });
    }
    if ci_contains(msg, "waiting for editor turn") || ci_contains(msg, "waiting for the editor turn") {
        return Some(CatalogEntry {
            code: "QUEUE_TIMEOUT",
            phase: "queue",
            executed: "no",
            retryable: true,
            next: vec![
                format!("{CLI} queue --game <project> (who holds the Editor and for how long)"),
                format!("stale holder: {CLI} release --game <project>; otherwise wait or ask the user"),
            ],
        });
    }
    if ci_contains(msg, "timed out")
        || ci_contains(msg, "timeouterror")
        || ci_contains(msg, "aborted due to timeout")
    {
        return Some(CatalogEntry {
            code: "TIMEOUT",
            phase: "run",
            executed: "unknown",
            retryable: true,
            next: vec![
                "check whether it already ran (tree / get / logs) before sending a write command again".into(),
                format!("{CLI} status --game <project> (is the Editor busy?)"),
            ],
        });
    }
    if ci_contains(msg, "has no eventsystem") {
        return Some(CatalogEntry {
            code: "NO_EVENT_SYSTEM",
            phase: "run",
            executed: "no",
            retryable: false,
            next: vec!["add EventSystem + StandaloneInputModule (or InputSystemUIInputModule) via edit {op:\"create\", path:\"EventSystem\", components:[\"EventSystem\",\"StandaloneInputModule\"]}".into()],
        });
    }
    if ci_contains(msg, "is behind camera") {
        return Some(CatalogEntry {
            code: "BEHIND_CAMERA",
            phase: "input",
            executed: "no",
            retryable: false,
            next: vec!["target object is outside the camera frustum: inspect its position with get or capture with shot mode \"focus\"".into()],
        });
    }
    if ci_contains(msg, "econnrefused")
        || ci_contains(msg, "econnreset")
        || ci_contains(msg, "fetch failed")
        || ci_contains(msg, "socket hang up")
    {
        return Some(CatalogEntry {
            code: "CONNECT_FAILED",
            phase: "connect",
            executed: "unknown",
            retryable: true,
            next: vec![
                format!("{CLI} status --game <project>"),
                format!("{CLI} up --game <project> (if Unity is not running)"),
            ],
        });
    }
    None
}

pub fn describe_error(message: &str, cmd: Option<&str>, via_mcp: bool) -> Option<ErrorInfo> {
    let hit = match_catalog(message)?;
    let read_only = cmd.map(is_read_only_cmd).unwrap_or(false);
    let safe_to_retry = hit.retryable && (hit.executed == "no" || read_only);
    let executed = if read_only && hit.executed == "unknown" {
        "unknown (read-only command)"
    } else {
        hit.executed
    };
    let next = if via_mcp {
        hit.next.iter().map(|s| adapt_next_for_mcp(s)).collect()
    } else {
        hit.next
    };
    Some(ErrorInfo {
        code: hit.code,
        phase: hit.phase,
        executed,
        retryable: hit.retryable,
        safe_to_retry,
        next,
    })
}

pub fn error_next_lines(info: &ErrorInfo) -> Vec<String> {
    let mut lines = vec![format!(
        "  ({} · ran: {} · safe to retry as is: {})",
        info.code,
        info.executed,
        if info.safe_to_retry { "yes" } else { "no" }
    )];
    for n in &info.next {
        lines.push(format!("  next: {n}"));
    }
    lines
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn errcodes_classification_and_mcp_adaptation() {
        let e1 = describe_error("Assets/Foo.cs(10,5): error CS1002: ; expected", Some("compile"), false).unwrap();
        assert_eq!(e1.code, "COMPILE_ERROR");
        assert!(!e1.safe_to_retry);

        let e2 = describe_error("connect ECONNREFUSED 127.0.0.1:1234", Some("tree"), true).unwrap();
        assert_eq!(e2.code, "CONNECT_FAILED");
        assert!(e2.safe_to_retry);
        assert_eq!(e2.executed, "unknown (read-only command)");
        assert!(e2.next[0].contains("call unity_status"));
    }
}
