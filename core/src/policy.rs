use pulldown_cmark::{Event, Parser, TagEnd};
use regex::Regex;
use std::{collections::HashMap, sync::LazyLock};
use unicode_general_category::{GeneralCategory, get_general_category};

static CREDENTIAL: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r"-----BEGIN [A-Z ]*PRIVATE KEY-----|",
        r"\b(?:sk-|gh[pousr]_|github_pat_|AKIA|ASIA|xox[baprs]-|eyJ)[A-Za-z0-9._/-]{10,}|",
        r"(?i:(?:password|passwd|secret|api[_-]?key|token|authorization|private[_-]?key)\s*[:=]\s*\S|\bbearer\s+[-A-Za-z0-9._~/+=]{12,})|",
        r"://[^/\s:]+:[^/\s]+@|(?m:^\s*(?:export +)?[A-Z_][A-Z0-9_]*=\S{12,})"
    )).expect("constant credential pattern")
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
pub fn sensitive(text: &str) -> bool {
    let text = visible(text);
    if CREDENTIAL.is_match(&text) {
        return true;
    }
    text.split_whitespace().any(|token| {
        if token.len() < 16
            || !token.is_ascii()
            || token.starts_with("https://")
            || token.starts_with("http://")
        {
            return false;
        }
        // Exempt canonical version identifiers. A 32/64-digit hex string
        // is ambiguous with real keys, so keep those conservative.
        if (token.len() == 40 && token.bytes().all(|c| c.is_ascii_hexdigit()))
            || (token.len() == 36 && uuid::Uuid::parse_str(token).is_ok())
        {
            return false;
        }
        let mut counts = HashMap::new();
        for c in token.bytes() {
            *counts.entry(c).or_insert(0usize) += 1;
        }
        let entropy = counts
            .values()
            .map(|n| {
                let p = *n as f64 / token.len() as f64;
                -p * p.log2()
            })
            .sum::<f64>();
        entropy >= 3.65
            && token.contains(|c: char| c.is_ascii_digit())
            && token.contains(|c: char| c.is_ascii_alphabetic())
    })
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
}
