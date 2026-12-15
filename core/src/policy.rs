use pulldown_cmark::{Event, Parser, TagEnd};
use regex::Regex;
use std::{borrow::Cow, sync::LazyLock};
use unicode_general_category::{GeneralCategory, get_general_category};

static CREDENTIAL: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r"-----BEGIN [A-Z ]*PRIVATE KEY-----|",
        r"\b(?:sk-|[sr]k_(?:live|test)_|gh[pousr]_|github_pat_|glpat-|AKIA|ASIA|xox[baprs]-|eyJ)[A-Za-z0-9._/-]{10,}|",
        r"(?i:\bbearer\s+[-A-Za-z0-9._~/+=]{12,})|",
        r#"://[^/\s:@"'<>]*:[^/\s@"'<>]+@"#
    )).expect("constant credential pattern")
});
static ASSIGNMENT: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r#"(?i:password|passwd|secret|api[_-]?key|token|authorization|private[_-]?key|access[_-]?key)"#,
        r#"["']?\s*([:=])\s*(\S+)"#
    )).expect("credential assignment")
});
static PASSWORD_INPUT: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r#"(?i)<input\s+[^>]*\b(?:type|name)\s*=\s*["']?password\b[^>]*>"#)
        .expect("password input")
});
static INPUT_VALUE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r#"(?i)\bvalue\s*=\s*["']?[^"'\s>]+"#).expect("nonempty input value")
});
static ENV: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?m)^[ \t]*(?:export +)?([A-Z_][A-Z0-9_]*)=(\S{12,})")
        .expect("environment assignment")
});
// Only split expressions with recognizable syntax. Punctuation inside a
// standalone password contributes to its entropy and must stay intact.
static STRUCTURED: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r"(?i)^(?:",
        r"(?:https?://|file://|[a-z]:[\\/]|(?:\.{1,2}|~)?[\\/])\S+|",
        r"(?:[a-z0-9_.-]+[\\/])+[a-z0-9_.-]+\.[a-z0-9]+|",
        r"[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}|",
        r"v?[0-9]+\.[0-9]+\.[0-9]+(?:[-+][a-z0-9.-]+)*|",
        r"[a-z_$][a-z0-9_$.]*\(.*\);?",
        r")$"
    ))
    .expect("structured clipboard token")
});

pub fn visible(text: &str) -> String {
    text.chars()
        .filter(|c| match get_general_category(*c) {
            GeneralCategory::Format => false,
            GeneralCategory::Control => matches!(c, '\t' | '\n' | '\r'),
            GeneralCategory::NonspacingMark => {
                !matches!(*c, '\u{fe00}'..='\u{fe0f}' | '\u{e0100}'..='\u{e01ef}' | '\u{034f}')
            }
            _ => true,
        })
        .collect()
}
fn normalized(text: &str) -> Cow<'_, str> {
    // Large RTF and HTML representations are often already plain ASCII.
    if text
        .bytes()
        .all(|c| matches!(c, b' '..=b'~' | b'\t' | b'\n' | b'\r'))
    {
        Cow::Borrowed(text)
    } else {
        Cow::Owned(visible(text))
    }
}

fn known_secret(text: &str) -> bool {
    if CREDENTIAL.is_match(text)
        || PASSWORD_INPUT
            .find_iter(text)
            .any(|tag| INPUT_VALUE.is_match(tag.as_str()))
    {
        return true;
    }
    for field in ASSIGNMENT.captures_iter(text) {
        // A type annotation alone is ordinary code. Quoted values and
        // assignments such as token: String = "..." still indicate credentials.
        let value = field.get(2).unwrap();
        let is_type = matches!(
            value.as_str().trim_end_matches([',', ';', ')', '?']),
            "String" | "string"
        );
        if &field[1] != ":" || !is_type || text[value.end()..].trim_start().starts_with('=') {
            return true;
        }
    }
    ENV.captures_iter(text)
        .any(|env| &env[1] != "PATH" || !STRUCTURED.is_match(env[2].trim_matches(['\'', '"'])))
}

/// How a clip may be stored and shared. Ordered from least to most restricted
/// so the strictest verdict across a clip's representations wins.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub enum Class {
    /// Regular history: may sync, be archived and be read by agents.
    Ordinary,
    /// Possibly a secret. Stays in this device's history only.
    #[cfg_attr(
        not(test),
        expect(
            dead_code,
            reason = "constructed once the tiered detector replaces the stub"
        )
    )]
    Private,
    /// A credential. Goes to the Sensitive Vault.
    Secret,
}

/// Classify plain text, including its entropy.
pub fn classify(text: &str) -> Class {
    if sensitive(text) {
        Class::Secret
    } else {
        Class::Ordinary
    }
}

/// Classify an HTML or RTF representation by credential signatures only.
/// Its plain-text fallback is classified separately.
/// Whether short metadata (an agent or slot name, a purpose, a label) carries
/// a recognisable credential. Metadata is shown in the UI and the audit log,
/// so it is checked for credential signatures only, never for randomness.
pub fn signature(text: &str) -> bool {
    sensitive(text)
}
pub fn classify_markup(raw: &str) -> Class {
    if embedded_secret(raw) {
        Class::Secret
    } else {
        Class::Ordinary
    }
}

fn embedded_secret(text: &str) -> bool {
    known_secret(&normalized(text))
}

fn sensitive(text: &str) -> bool {
    let text = normalized(text);
    known_secret(&text)
        || text.split_whitespace().any(|token| {
            if token.len() < 16 {
                return false;
            }
            let value = token
                .strip_prefix("PATH=")
                .unwrap_or(token)
                .trim_matches(['\'', '"']);
            if STRUCTURED.is_match(value) {
                // Inspect individual components so the surrounding syntax
                // cannot inflate the entropy score of ordinary text.
                if value.ends_with(')') || value.ends_with(");") {
                    return value
                        .split(['(', ')', '[', ']', '.', ',', '\'', '"'])
                        .any(high_entropy);
                }
                value
                    .split([
                        '/', '\\', '.', ':', '@', '(', ')', '[', ']', '?', '&', '=', ',', '\'',
                        '"', ';', '-', '_',
                    ])
                    .any(high_entropy)
            } else {
                high_entropy(token)
            }
        })
}

fn high_entropy(token: &str) -> bool {
    if token.len() < 16 || !token.is_ascii() {
        return false;
    }
    let hex = token.bytes().all(|c| c.is_ascii_hexdigit());
    // Preserve common commit and UUID identifiers. Bare 32/64-digit hex
    // strings remain ambiguous with keys, so keep those conservative.
    if (token.len() == 40 && hex) || (token.len() == 36 && uuid::Uuid::parse_str(token).is_ok()) {
        return false;
    }
    let mut counts = [0u32; 128];
    for c in token.bytes() {
        counts[c as usize] += 1;
    }
    let entropy: f64 = counts
        .into_iter()
        .filter(|n| *n != 0)
        .map(|n| {
            let p = f64::from(n) / token.len() as f64;
            -p * p.log2()
        })
        .sum();
    if hex && matches!(token.len(), 32 | 64) {
        return entropy >= 3.2;
    }
    let upper = token.bytes().any(|c| c.is_ascii_uppercase());
    let lower = token.bytes().any(|c| c.is_ascii_lowercase());
    let digits = token.bytes().any(|c| c.is_ascii_digit());
    let symbols = token.contains(['!', '#', '$', '%', '^', '&', '*', '?']);
    entropy >= 3.65 && ((digits && (upper || lower)) || (upper && lower && symbols))
}
static TAGS: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?i)</?(?:html|div|p|a|strong|em|i|b|ul|ol|li|span|br|h[1-6]|pre|code|blockquote|script|style|table|tr|td|img|hr)(?:\s[^>]*)?/?>").expect("constant html pattern")
});
pub fn strip(text: &str) -> anyhow::Result<String> {
    let mut out = String::new();
    let mut markup = String::new();
    for event in Parser::new(text) {
        match event {
            Event::Text(v) | Event::Code(v) => {
                out.push_str(&v);
                markup.push_str(&v.replace('&', "&amp;").replace('<', "&lt;"));
            }
            Event::Html(v) | Event::InlineHtml(v) => {
                out.push_str(&v);
                if TAGS.is_match(&v) {
                    markup.push_str(&v)
                } else {
                    markup.push_str(&v.replace('<', "&lt;"))
                }
            }
            Event::SoftBreak
            | Event::HardBreak
            | Event::End(
                TagEnd::Paragraph | TagEnd::Heading(_) | TagEnd::Item | TagEnd::CodeBlock,
            ) => {
                out.push('\n');
                markup.push_str("<br>");
            }
            _ => {}
        }
    }
    if TAGS.is_match(text) {
        return Ok(html2text::from_read_with_decorator(
            markup.as_bytes(),
            10000,
            html2text::render::TrivialDecorator::new(),
        )?
        .trim_end()
        .into());
    }
    Ok(out.trim_end().into())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn corpus() {
        for (input, expected) in [
            ("Vec<String>", "Vec<String>"),
            ("a < b", "a < b"),
            ("snake_case", "snake_case"),
            ("**ready** [go](https://example.org)", "ready go"),
            ("<b>bold</b>", "bold"),
            ("x & y", "x & y"),
        ] {
            assert_eq!(strip(input).unwrap(), expected);
        }
    }
    #[test]
    fn classification() {
        assert!(sensitive("TOKEN=abc"));
        assert!(sensitive("ghp_abcdefghij123456"));
        for ordinary in [
            "a normal sentence",
            "task-management",
            "risk-assessment",
            "bearer of bad news",
            "count=0",
            "5cf3f35970f804c29cad201f2b729372d5501111",
            "6ab2614c-431c-4c93-8465-1bb9c30796de",
        ] {
            assert!(!sensitive(ordinary), "{ordinary}");
        }
        assert_eq!(visible("a\u{202e}b\nc"), "ab\nc");
    }

    #[test]
    fn ordinary_structured_text() {
        for text in [
            "/Users/dev/Documents/notes-2026-04-final.md",
            "~/workspace/release-2026/src/main.rs",
            "src/component-v2/ReportPanel.tsx",
            r"C:\Projects\release-v2\src\main.rs",
            "console.log(result[0].value)",
            "someone.name42@example.org",
            "file:///tmp/report-v2.pdf",
            "v1.2.3-beta.4+build.5678",
            "token: String",
            "fn parse(token: String) {",
            "PATH=/usr/local/bin:/usr/bin",
            r"export PATH=C:\Tools\bin;C:\Windows\System32",
        ] {
            assert!(!sensitive(text), "{text}");
        }
    }

    #[test]
    fn credentials_survive_structured_text_filters() {
        for text in [
            "h7!uN8#kL2%pS4@cF9",
            "qYp*NmL!vTx#ArGw",
            "console.log('h7!uN8#kL2%pS4@cF9')",
            "ec88aa3c0d0e7f67bc120481ee10aa76",
            "https://example.org/copy/h7uN8kL2pS4cF9tV",
            "file:///tmp/ghp_abcdefghij123456",
            "console.log('h7uN8kL2pS4cF9tV')",
            "https://example.org/?token=abc",
            "https://dev:pass@example.org",
            "https://:pass@example.org",
            "token: String = \"abc\"",
            "TOKEN=String",
            r#"{"token":"abc"}"#,
            "export OTHER=abcdefghijkl",
            "Bearer abcdefghijkl",
            "-----BEGIN OPENSSH PRIVATE KEY-----",
            "sk-abcdef\u{200b}ghijklm",
            "AKIAABCDEFGHIJKLMNOP",
            "github_pat_abcdefghijkl",
            "xoxb-abcdefghijkl",
        ] {
            assert!(sensitive(text), "{text}");
        }
    }

    #[test]
    fn rich_text_uses_signatures_instead_of_formatting_entropy() {
        for raw in [
            r#"<span style="font-size:12px;color:#0f39bc">Hello</span>"#,
            r#"<input type="password" value="">"#,
            r"{\rtf1\ansi\ansicpg1252\cocoartf2822\deff0{\fonttbl{\f0 Helvetica;}} Hello}",
        ] {
            assert!(!embedded_secret(raw), "{raw}");
        }
        for raw in [
            r#"<a href="https://dev:pass@example.org/">read</a>"#,
            r#"<div data-token="abc">read</div>"#,
            r#"<input type="password" value="abc">"#,
            r#"<input value="abc" name="password">"#,
            r#"<span title="Bearer abcdefghijkl">read</span>"#,
            r"{\rtf1\ansi{\*\comment ghp_abcdefghij123456} benign}",
            "<!-- sk-proj-abcdef\u{200b}ghijklm -->",
        ] {
            assert!(embedded_secret(raw), "{raw}");
        }
    }
}
