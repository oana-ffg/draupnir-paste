//! Content policy: which clips are credentials, which might be, and what
//! agents and metadata may contain.
//!
//! Classification has two tiers. Strong credential signatures (key headers,
//! known token prefixes, JWTs, URL userinfo, Authorization headers,
//! secret-named assignments and query parameters, filled password fields,
//! credential CLI flags, fixed app-password shapes) and whole-clip
//! high-confidence random tokens are `Secret`. Ambiguous hits (password-shaped
//! clips or lines of a short note, random runs inside larger text, TOTP seeds,
//! card numbers) are `Private`: they stay in local history but never sync and
//! are never shown to agents, so those rules can afford to be aggressive.

use base64::{
    Engine,
    alphabet::URL_SAFE,
    engine::{DecodePaddingMode, GeneralPurpose, GeneralPurposeConfig},
};
use pulldown_cmark::{Event, Parser, TagEnd};
use regex::Regex;
use std::{borrow::Cow, sync::LazyLock};
use unicode_general_category::{GeneralCategory, get_general_category};

/// How a clip may be stored and shared. Ordered from least to most restricted
/// so the strictest verdict across a clip's representations wins.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub enum Class {
    /// Regular history: may sync, be archived and be read by agents.
    Ordinary,
    /// Possibly a secret. Stays in this device's history only.
    Private,
    /// A credential. Goes to the Sensitive Vault.
    Secret,
}

/// Classify plain text (including OCR text) by signatures, shape and entropy.
pub fn classify(text: &str) -> Class {
    let text = normalized(text);
    let signed = text_signature(&text);
    if signed == Class::Secret {
        return Class::Secret;
    }
    let lone = lone_tokens(&text);
    let embedded = if embedded_random_run(&text) {
        Class::Private
    } else {
        Class::Ordinary
    };
    signed.max(lone).max(embedded)
}

/// Classify an HTML or RTF representation by credential signatures only, never
/// by entropy: formatting makes markup look random. The verdict matches the
/// signatures of plain text, including `Private` for a multi-word secret
/// value. Its plain-text fallback is classified separately.
pub fn classify_markup(raw: &str) -> Class {
    shared_signature(&normalized(raw))
}

/// Whether short metadata carries a recognisable credential: an agent or slot
/// name, or a label as every device accepts it from its peers. Names are
/// shown in the UI and the audit log, so they are checked for credential
/// signatures only, never for randomness. Purposes and labels chosen on this
/// device are classified in full.
pub fn signature(text: &str) -> bool {
    text_signature(&normalized(text)) == Class::Secret
}

// ---------------------------------------------------------------------------
// Invisible characters

/// Remove characters that render as nothing and can smuggle hidden text:
/// controls other than tab and newlines, format characters, Unicode
/// default-ignorable code points, Hangul and Braille fillers, and tag
/// characters. Line and paragraph separators become newlines. Variation
/// selectors 15/16 and zero-width joiners survive only inside emoji sequences,
/// where they are visible as part of a single glyph.
pub fn visible(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut kept: Option<char> = None;
    let mut chars = text.chars().peekable();
    while let Some(c) = chars.next() {
        let next = chars.peek().copied();
        let c = match c {
            '\u{2028}' | '\u{2029}' => '\n',
            '\u{fe0e}' | '\u{fe0f}' => {
                let after_emoji = kept.is_some_and(|p| {
                    pictographic(p)
                        || (matches!(p, '0'..='9' | '#' | '*') && next == Some('\u{20e3}'))
                });
                if !after_emoji {
                    continue;
                }
                c
            }
            '\u{200d}' => {
                let joins_emoji = kept.is_some_and(|p| pictographic(p) || p == '\u{fe0f}')
                    && next.is_some_and(pictographic);
                if !joins_emoji {
                    continue;
                }
                c
            }
            c if invisible(c) => continue,
            c => c,
        };
        out.push(c);
        kept = Some(c);
    }
    out
}

fn invisible(c: char) -> bool {
    match get_general_category(c) {
        GeneralCategory::Format => true,
        GeneralCategory::Control => !matches!(c, '\t' | '\n' | '\r'),
        _ => matches!(
            c,
            '\u{034f}'
                | '\u{115f}'
                | '\u{1160}'
                | '\u{17b4}'
                | '\u{17b5}'
                | '\u{180b}'..='\u{180f}'
                | '\u{2065}'
                | '\u{2800}'
                | '\u{3164}'
                | '\u{fe00}'..='\u{fe0f}'
                | '\u{ffa0}'
                | '\u{fff0}'..='\u{fff8}'
                | '\u{e0000}'..='\u{e0fff}'
        ),
    }
}

/// Characters that start or continue an emoji sequence (a superset of
/// Extended_Pictographic plus regional indicators and skin-tone modifiers).
fn pictographic(c: char) -> bool {
    matches!(
        c,
        '\u{a9}'
            | '\u{ae}'
            | '\u{203c}'
            | '\u{2049}'
            | '\u{2122}'
            | '\u{2139}'
            | '\u{2194}'..='\u{21aa}'
            | '\u{2300}'..='\u{23ff}'
            | '\u{24c2}'
            | '\u{25a0}'..='\u{27bf}'
            | '\u{2934}'..='\u{2935}'
            | '\u{2b00}'..='\u{2bff}'
            | '\u{3030}'
            | '\u{303d}'
            | '\u{3297}'
            | '\u{3299}'
            | '\u{1f000}'..='\u{1faff}'
    )
}

/// The text the detector inspects: visible characters only, with fullwidth
/// ASCII forms folded so `ｐａｓｓｗｏｒｄ：` reads as `password:`.
fn normalized(text: &str) -> Cow<'_, str> {
    // Large RTF and HTML representations are often already plain ASCII.
    if text
        .bytes()
        .all(|c| matches!(c, b' '..=b'~' | b'\t' | b'\n' | b'\r'))
    {
        return Cow::Borrowed(text);
    }
    Cow::Owned(
        visible(text)
            .chars()
            .map(|c| match c {
                '\u{ff01}'..='\u{ff5e}' => char::from_u32(c as u32 - 0xfee0).unwrap_or(c),
                '\u{3000}' => ' ',
                c => c,
            })
            .collect(),
    )
}

// ---------------------------------------------------------------------------
// Secret tier: credential signatures

static TOKEN: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r"-----BEGIN [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----|PuTTY-User-Key-File-[0-9]+:|",
        r"\b(?:",
        r"sk-(?:(?:ant|proj|svcacct|admin)-[A-Za-z0-9_-]{20,}|[A-Za-z0-9]{20,})",
        r"|[rs]k_(?:live|test)_[A-Za-z0-9]{10,}",
        r"|gh[pousr]_[A-Za-z0-9]{10,}",
        r"|github_pat_[A-Za-z0-9_]{10,}",
        r"|glpat-[A-Za-z0-9_-]{10,}",
        r"|(?:AKIA|ASIA)[0-9A-Z]{16}\b",
        r"|xox[abeoprs]-[A-Za-z0-9-]{10,}",
        r"|AIza[0-9A-Za-z_-]{35}",
        r"|hf_[A-Za-z0-9]{30,}",
        r"|npm_[A-Za-z0-9]{36}",
        r"|pypi-AgE[A-Za-z0-9_-]{50,}",
        r"|SG\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}",
        r"|AGE-SECRET-KEY-1[0-9A-Z]{58}",
        r"|GOCSPX-[A-Za-z0-9_-]{20,}",
        r"|[0-9]{8,10}:AA[0-9A-Za-z_-]{33}",
        r")|",
        r"hooks\.slack\.com/(?:services|workflows|triggers)/[A-Za-z0-9/_-]{20,}|",
        r"discord(?:app)?\.com/api/webhooks/[0-9]+/[A-Za-z0-9_-]{20,}",
    ))
    .expect("constant token pattern")
});
static USERINFO: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r#"://[^/\s:@"'<>\[\]]*:([^/\s@"'<>\[\]]+)@"#).expect("constant userinfo pattern")
});
static JWT: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"\b(eyJ[A-Za-z0-9_-]{8,})\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}")
        .expect("constant JWT pattern")
});
// The credential is RFC 7235 `token68` characters, so templates such as
// `Bearer ${token}`, `Bearer <token>` and `Basic {}` never match.
static AUTHORIZATION: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r#"(?i)\bauthorization["']?\s*:\s*["']?(?:basic|bearer|token|digest|negotiate)\s+"#,
        r"([-A-Za-z0-9._~+/=]{8,})",
    ))
    .expect("constant authorization pattern")
});
static BEARER: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?i)\bbearer\s+([-A-Za-z0-9._~/+=]{12,})").expect("constant bearer pattern")
});
// A secret-named key, an optional closing quote, a separator and a value.
// `lead` is present when the key starts its line (YAML, INI, env files).
// Match just the first non-space character so the value is required even
// when the engine must backtrack over '='. Scan the rest in assignments().
static ASSIGNMENT: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r#"(?mi)(?P<lead>^[ \t]*(?:(?:export|set)[ \t]+|-[ \t]+)?)?\b"#,
        r#"(?P<key>[A-Za-z0-9_.-]*?(?:pass(?:word|wd|phrase)|pwd|secret|api[_.-]?key|token"#,
        r#"|authorization|private[_.-]?key|access[_.-]?key|secret[_.-]?key"#,
        r#"|kodeord|adgangskode|passwort|kennwort))"#,
        r#"(?P<close>["'])?(?P<before>[ \t]*)(?P<sep>[:=])(?P<eq>=*)(?P<after>[ \t]*)"#,
        r#"(?P<value>\S)"#,
    ))
    .expect("constant assignment pattern")
});
static PROSE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r"(?i)\b(?:password|passwd|passcode|kodeord(?:et)?|adgangskode(?:n)?|passwort|kennwort)",
        r"\s+(?:is|er|ist|lautet)\s+(\S{6,})",
    ))
    .expect("constant prose pattern")
});
static ENV: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?m)^[ \t]*(?:export[ \t]+)?([A-Z][A-Z0-9_]*)=(\S+)")
        .expect("constant environment pattern")
});
static CLI: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r"\bmysql(?:dump)?\b[^\n]*[ \t]-p([^\s-]\S*)|",
        r"\bcurl\b[^\n]*[ \t](?:-u|--user)[ \t]+[^\s:]+:(\S+)|",
        r"\bsshpass[ \t]+-p[ \t]*(\S+)|",
        r"\b(?:PGPASSWORD|MYSQL_PWD)=(\S+)",
    ))
    .expect("constant command-line credential pattern")
});
static APP_PASSWORD: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^[a-z]{4}-[a-z]{4}-[a-z]{4}-[a-z]{4}$|^[a-z]{4} [a-z]{4} [a-z]{4} [a-z]{4}$")
        .expect("constant app password pattern")
});
static APPLE_PASSWORD: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^[a-zA-Z0-9]{6}-[a-zA-Z0-9]{6}-[a-zA-Z0-9]{6}$")
        .expect("constant Apple password pattern")
});
// A complete template expression: `<token>`, `$TOKEN`, `$1`, `$env:TOKEN`,
// `${TOKEN}`, `${{ secrets.TOKEN }}`, `$(cmd)`, `#{token}`, `{{ token }}`,
// `{% token %}`, `{}`, `{token}`, `%s`, `%(token)s`, `%TOKEN%`.
static PLACEHOLDER: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r"^(?:<[^<>]+>|\$(?:env:)?[A-Za-z_][A-Za-z0-9_]*|\$[0-9@*#?]",
        r"|\$\{[^{}]*\}|\$\{\{[^{}]*\}\}|\$\([^()]*\)|#\{[^{}]*\}",
        r"|\{\{[^{}]*\}\}|\{%[^{}]*%\}|\{[A-Za-z0-9_.:!]*\}",
        r"|%[sd]|%\([A-Za-z_][A-Za-z0-9_]*\)[sd]|%[A-Za-z_][A-Za-z0-9_]*%)$",
    ))
    .expect("constant placeholder pattern")
});
// A program identifier, optionally a dotted path: `token2`,
// `config.password`, `process.env.TOKEN`.
static IDENTIFIER: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^[A-Za-z_$][A-Za-z0-9_$]*(?:\.[A-Za-z_$][A-Za-z0-9_$]*)*$")
        .expect("constant identifier pattern")
});
static PASSWORD_INPUT: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r#"(?i)<input\s+[^>]*\b(?:type|name)\s*=\s*["']?password\b[^>]*>"#)
        .expect("password input")
});
static INPUT_VALUE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r#"(?i)\bvalue\s*=\s*["']?[^"'\s>]+"#).expect("nonempty input value")
});

/// Signatures that apply to plain text and markup alike, including a filled
/// password field copied as HTML source. Returns `Private` for a
/// secret-named key with a quoted multi-word value (likely UI copy, possibly
/// a passphrase).
fn shared_signature(text: &str) -> Class {
    if TOKEN.is_match(text)
        || userinfo(text)
        || jwt(text)
        || authorization(text)
        || bearer(text)
        || password_input(text)
    {
        return Class::Secret;
    }
    assignment(text)
}

/// All plain-text signatures: the shared ones plus prose, environment
/// variables, command-line flags and fixed app-password shapes.
fn text_signature(text: &str) -> Class {
    let shared = shared_signature(text);
    if shared == Class::Secret
        || prose(text)
        || environment(text)
        || command_line(text)
        || app_password(text.trim())
    {
        Class::Secret
    } else {
        shared
    }
}

fn password_input(text: &str) -> bool {
    PASSWORD_INPUT
        .find_iter(text)
        .any(|tag| INPUT_VALUE.is_match(tag.as_str()))
}

fn userinfo(text: &str) -> bool {
    USERINFO
        .captures_iter(text)
        .any(|found| !placeholder(&found[1]))
}

/// A JWT is three base64url segments whose header decodes to JSON naming an
/// algorithm. Other `eyJ…` strings (Amazon search state, cursors) are data.
fn jwt(text: &str) -> bool {
    const LENIENT: GeneralPurpose = GeneralPurpose::new(
        &URL_SAFE,
        GeneralPurposeConfig::new()
            .with_decode_padding_mode(DecodePaddingMode::Indifferent)
            .with_decode_allow_trailing_bits(true),
    );
    JWT.captures_iter(text).any(|found| {
        LENIENT
            .decode(&found[1])
            .is_ok_and(|header| header.windows(5).any(|w| w == b"\"alg\""))
    })
}

fn authorization(text: &str) -> bool {
    AUTHORIZATION
        .captures_iter(text)
        .any(|found| !placeholder(&found[1]))
}

/// `Bearer` followed by something token-shaped. Plain words ("Bearer
/// authentication") are prose.
fn bearer(text: &str) -> bool {
    BEARER.captures_iter(text).any(|found| {
        let value = &found[1];
        value.contains(|c: char| c.is_ascii_digit() || "._~/+=-".contains(c))
            || (value.contains(|c: char| c.is_ascii_uppercase())
                && value.contains(|c: char| c.is_ascii_lowercase()))
    })
}

/// Return the quoted prefix, including delimiters. Count Unicode scalars
/// like the regex, without compiling 256 copies of each negated class.
/// A bare CR is allowed, but LF or a missing closer invalidates the prefix.
fn quoted_prefix(text: &str) -> Option<&str> {
    let quote = text.chars().next().filter(|c| "\"'`".contains(*c))?;
    let (end, delimiter) = text
        .char_indices()
        .skip(1)
        .take(257)
        .find(|&(_, c)| c == quote || c == '\n')?;
    (delimiter == quote).then(|| &text[..=end])
}

fn typed_literal(rest: &str) -> Option<&str> {
    let value = rest
        .trim_start_matches([' ', '\t'])
        .strip_prefix('=')?
        .trim_start_matches([' ', '\t']);
    if value.starts_with('`') {
        return None;
    }
    quoted(quoted_prefix(value)?)
}

/// Start the next search exactly after the chosen value. A bounded quote
/// can span spaces or end before punctuation. If it fails, consume the
/// whole non-whitespace token, including the opening quote.
fn assignments(text: &str) -> impl Iterator<Item = (regex::Captures<'_>, std::ops::Range<usize>)> {
    let mut cursor = 0;
    std::iter::from_fn(move || {
        let found = ASSIGNMENT.captures_at(text, cursor)?;
        let start = found.name("value").expect("required value").start();
        let tail = &text[start..];
        let len = quoted_prefix(tail).map_or_else(
            || tail.find(char::is_whitespace).unwrap_or(tail.len()),
            str::len,
        );
        cursor = start + len;
        Some((found, start..cursor))
    })
}

/// A secret-named key with a literal value. Code that merely names a secret
/// (`token: String`, `let token = getToken();`, `password == other`,
/// `f(password=password)`) is not a credential, and neither is a pagination
/// cursor (`nextPageToken=2`).
fn assignment(text: &str) -> Class {
    let mut verdict = Class::Ordinary;
    // The current line's end and whether the line ends a statement (`…;`),
    // found once per line so that many assignments on one long line stay
    // linear.
    let mut line_end = 0;
    let mut statement_line = false;
    for (found, range) in assignments(text) {
        let key = &found["key"];
        let value_end = range.end;
        let value = &text[range];
        // `:=` is an assignment; `==`, `===` and `= =` are comparisons.
        let sep = match (&found["sep"], &found["eq"]) {
            (sep, "") => sep,
            (":", "=") => "=",
            _ => continue,
        };
        if pagination(key) {
            continue;
        }
        let key_start = found.name("key").map_or(0, |m| m.start());
        let preceding = text[..key_start].chars().next_back();
        // A quote after the key closes a quoted key (`"password": …`); after
        // a bare word it ends a string (`? "New password" : "Old"`).
        if found.name("close").is_some() && !matches!(preceding, Some('"' | '\'')) {
            continue;
        }
        let rest = &text[value_end..];
        let tight = found["before"].is_empty() && found["after"].is_empty();
        if sep == "=" && tight && matches!(preceding, Some('?' | '&' | '#')) {
            // A query, fragment or form parameter: a literal that runs to the
            // next parameter or the end of the link. Numbers are counts and
            // page cursors.
            let parameter = value
                .split(['&', '#', '"', '\'', '`', '<', '>', ')', ']'])
                .next()
                .unwrap_or(value)
                .trim_end_matches(['.', ',', ';']);
            if placeholder(parameter) || parameter.bytes().all(|c| c.is_ascii_digit()) {
                continue;
            }
            return Class::Secret;
        }
        if let Some(inner) = quoted(value) {
            // `"Bearer " + token`: the literal only starts an expression.
            if placeholder(inner)
                || same_word(inner, key)
                || version(inner)
                || rest.trim_start().starts_with('+')
            {
                continue;
            }
            if inner.contains(char::is_whitespace) {
                // UI copy or a passphrase, unless it ends in a placeholder
                // (`Bearer <token>`). Backticks around words are template
                // literals or Markdown code spans.
                let templated = inner
                    .split_whitespace()
                    .next_back()
                    .is_some_and(placeholder);
                if !value.starts_with('`') && !templated {
                    verdict = Class::Private;
                }
                continue;
            }
            return Class::Secret;
        }
        let unquoted = enclosed(value);
        let bare = bare_value(unquoted);
        if placeholder(bare) || code(bare) || same_word(bare, key) || version(bare) {
            continue;
        }
        let at_line_start = found.name("lead").is_some();
        let secret = if sep == "=" {
            // Line starts and `Server=…;Password=…;` hold literals.
            let literal_context = at_line_start || preceding == Some(';');
            if line_end < value_end {
                line_end = rest.find('\n').map_or(text.len(), |i| value_end + i);
                statement_line = text[..line_end].trim_end().ends_with(';');
            }
            // `token = parent2;`, `token = a ? b : c;` and `token = !other`:
            // in code, credentials are quoted.
            let expression =
                !tight && (unquoted.ends_with(';') || statement_line || unquoted.starts_with('!'));
            (literal_context && tight) || (!expression && credential_like(bare))
        } else if let Some(literal) = typed_literal(rest) {
            // `token: String = "…"`: the annotation names a type, the
            // literal after it is the value.
            if placeholder(literal) {
                continue;
            }
            true
        } else {
            // `token: str`, `token: Option<String>,`, `token: string|null`,
            // `f(token: AuthToken2)` and `key: Ed25519Key;` name types.
            // References, tuples and arrays are already code.
            let annotation = TYPES.contains(&bare.to_ascii_lowercase().as_str())
                || value
                    .find(['<', '|', ',', ';', ')'])
                    .is_some_and(|end| type_name(&value[..end]));
            // YAML and INI lines, quoted keys and flow mappings
            // (`{user: demo, password: …}`) hold literals. In braces a plain
            // identifier is a variable (`{ token: token2 }`).
            let prefix = text[..key_start].trim_end_matches([' ', '\t']);
            let before = prefix.chars().next_back();
            let literal_context = at_line_start
                || matches!(before, Some('"' | '\''))
                || (matches!(before, Some('{' | ',')) && !IDENTIFIER.is_match(bare));
            !annotation && literal_context && credential_like(bare)
        };
        if secret {
            return Class::Secret;
        }
    }
    verdict
}

/// Keys of pagination cursors, which are not credentials.
fn pagination(key: &str) -> bool {
    let key = key.to_ascii_lowercase().replace(['_', '-', '.'], "");
    [
        "pagetoken",
        "paginationtoken",
        "nexttoken",
        "continuationtoken",
        "synctoken",
    ]
    .iter()
    .any(|cursor| key.ends_with(cursor))
}

/// An unquoted value up to the quote that ends the string or code span the
/// assignment sits in (`"TOKEN=demo".utf8`, `f"password={password!r}"`).
fn enclosed(value: &str) -> &str {
    value
        .char_indices()
        .skip(1)
        .find(|(_, c)| matches!(c, '"' | '\'' | '`'))
        .map_or(value, |(end, _)| &value[..end])
}

/// A bare value without the punctuation that follows it in code and prose
/// (`x,`, `f(x)`, `{a: x}`), keeping brackets the value opened itself
/// (`{token}`).
fn bare_value(value: &str) -> &str {
    let unmatched = |close: char, open: char| {
        value
            .matches(close)
            .count()
            .saturating_sub(value.matches(open).count())
    };
    let mut excess = [
        unmatched(')', '('),
        unmatched(']', '['),
        unmatched('}', '{'),
    ];
    let mut bare = value;
    loop {
        bare = bare.trim_end_matches([',', ';', ':']);
        let index = match bare.chars().next_back() {
            Some(')') => 0,
            Some(']') => 1,
            Some('}') => 2,
            _ => return bare,
        };
        if excess[index] == 0 {
            return bare;
        }
        excess[index] -= 1;
        bare = &bare[..bare.len() - 1];
    }
}

/// A type name: built in (`str`, `u64`) or a path made of words (`Option`,
/// `std::sync::Arc`, `Ed25519Key`).
fn type_name(name: &str) -> bool {
    TYPES.contains(&name.to_ascii_lowercase().as_str())
        || (name
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || c == b'_' || c == b':')
            && identifier_ish(name))
}

/// Type names that follow a `name:` annotation in Rust, Python, TypeScript,
/// Swift and Kotlin.
const TYPES: [&str; 22] = [
    "str",
    "string",
    "bytes",
    "int",
    "number",
    "bool",
    "boolean",
    "any",
    "unknown",
    "option",
    "optional",
    "secret",
    "secretstring",
    "char",
    "data",
    "u8",
    "i32",
    "i64",
    "u32",
    "u64",
    "usize",
    "void",
];

/// Values that are program text rather than a literal, including member
/// paths (`self.key_password`). `Demo.Clip42!` is a literal.
fn code(value: &str) -> bool {
    const KEYWORDS: [&str; 16] = [
        "await",
        "new",
        "none",
        "null",
        "nil",
        "undefined",
        "true",
        "false",
        "self",
        "this",
        "os",
        "process",
        "env",
        "getenv",
        "input",
        "prompt",
    ];
    ["(", "::", "[", "${", "$(", "{{", "://", "->"]
        .iter()
        .any(|syntax| value.contains(syntax))
        || value.starts_with(['&', '*', '>', '/', '~', ':'])
        || value.starts_with("./")
        || (value.contains('.') && IDENTIFIER.is_match(value))
        || KEYWORDS.contains(&value.to_ascii_lowercase().as_str())
}

/// Values that stand in for a credential in documentation, templates and
/// format strings. Only complete stand-ins count: masks with no letters or
/// digits but `x` (`****`, `xxxx-xxxx`, empty), template expressions
/// (`<token>`, `$TOKEN`, `{}`, `%s`), stand-in words (`your-key`,
/// `example_token`, `changeme`, `jwt-placeholder`) and constant names such as
/// `HEADER.PAYLOAD.SIGNATURE`. A literal that only starts like one
/// (`$2b$12$…`, `%24Demo42!`) is a value.
fn placeholder(value: &str) -> bool {
    let lower = value.to_ascii_lowercase();
    let stand_in_word = lower
        .bytes()
        .all(|c| c.is_ascii_lowercase() || matches!(c, b'_' | b'-' | b'.'))
        && (["your", "example", "changeme", "xxx"]
            .iter()
            .any(|prefix| lower.starts_with(prefix))
            || lower.contains("placeholder"));
    let constant_name = value.contains(['.', '_', '-'])
        && !value.contains(|c: char| c.is_ascii_lowercase() || c.is_ascii_digit())
        && identifier_ish(value);
    value
        .chars()
        .all(|c| matches!(c, 'x' | 'X') || !c.is_alphanumeric())
        || PLACEHOLDER.is_match(value)
        || stand_in_word
        || constant_name
}

/// Version numbers and ranges in manifests (`1.2.1`, `^7.0.0`, `~2.3`).
fn version(value: &str) -> bool {
    VERSION.is_match(value.trim_start_matches(['^', '~', '>', '<', '=']))
}

/// The contents of a quoted value, if `value` is quoted.
fn quoted(value: &str) -> Option<&str> {
    let quote = value.chars().next().filter(|c| "\"'`".contains(*c))?;
    let inner = value.strip_prefix(quote)?.strip_suffix(quote)?;
    Some(inner)
}

/// `"password": "Password"` is a label, not a credential.
fn same_word(value: &str, key: &str) -> bool {
    let fold = |s: &str| {
        s.chars()
            .filter(char::is_ascii_alphanumeric)
            .map(|c| c.to_ascii_lowercase())
            .collect::<String>()
    };
    let (value, key) = (fold(value), fold(key));
    !value.is_empty() && key.ends_with(&value)
}

/// Whether a value looks like a chosen or generated credential rather than a
/// word: it has a digit, a symbol, or case changes inside a non-word.
fn credential_like(value: &str) -> bool {
    value.chars().count() >= 6
        && (value.contains(|c: char| c.is_ascii_digit())
            || value.contains(|c: char| !c.is_alphanumeric() && !"_-.".contains(c))
            || (value.chars().skip(1).any(|c| c.is_uppercase())
                && value.contains(char::is_lowercase)
                && !identifier_ish(value)))
}

/// "The new password is “Xk9#mPq2vL7nR4sT”." and its Danish and German forms.
fn prose(text: &str) -> bool {
    PROSE.captures_iter(text).any(|found| {
        let value = found[1]
            .trim_start_matches(['"', '\'', '“', '„', '”', '‘', '’', '«', '»'])
            .trim_end_matches([
                '.', ',', ';', ':', '!', '?', '…', ')', ']', '"', '\'', '“', '”', '’', '»',
            ]);
        credential_like(value)
    })
}

/// `NAME=value` lines whose name says it holds a credential. Names ending in a
/// weak word (`DB_PASS`, `API_KEY`) or containing a strong one
/// (`SECRET_KEY_BASE`) count; `TERM_SESSION_ID`, `AUTH_ENABLED=true` and
/// `NEXTAUTH_URL=…` do not.
fn environment(text: &str) -> bool {
    const STRONG: [&str; 6] = [
        "SECRET",
        "TOKEN",
        "PASSWORD",
        "PASSWD",
        "PASSPHRASE",
        "APIKEY",
    ];
    const LAST: [&str; 12] = [
        "KEY",
        "AUTH",
        "CRED",
        "CREDS",
        "CREDENTIAL",
        "CREDENTIALS",
        "PRIVATE",
        "SESSION",
        "COOKIE",
        "SIGNATURE",
        "PASS",
        "PWD",
    ];
    ENV.captures_iter(text).any(|found| {
        let mut parts = found[1].split('_').filter(|part| !part.is_empty());
        let named = parts.clone().any(|part| STRONG.contains(&part))
            || parts.next_back().is_some_and(|last| LAST.contains(&last));
        let value = found[2].trim_matches(['"', '\'']);
        named
            && !placeholder(value)
            && !version(value)
            && !code(value)
            && !value.bytes().all(|c| c.is_ascii_digit())
            && !["true", "false", "yes", "no", "on", "off"]
                .contains(&value.to_ascii_lowercase().as_str())
            && credential_like(value)
    })
}

/// Passwords given on a command line: `mysql -pX`, `curl -u user:X`,
/// `sshpass -p X`, `PGPASSWORD=X`.
fn command_line(text: &str) -> bool {
    CLI.captures_iter(text).any(|found| {
        let value = found
            .iter()
            .skip(1)
            .flatten()
            .next()
            .map_or("", |m| m.as_str())
            .trim_matches(['"', '\'']);
        !placeholder(value)
    })
}

/// Whole-clip app-password shapes: Apple app-specific (`abcd-efgh-ijkl-mnop`),
/// Google app passwords (`abcd efgh ijkl mnop`) and Apple's generated strong
/// passwords (`abcdef-ghIjk1-lmnopq`). Four real 4-letter words joined by
/// hyphens (a branch name) are not an app password.
fn app_password(clip: &str) -> bool {
    if APP_PASSWORD.is_match(clip) {
        return !clip.split(['-', ' ']).all(wordlike);
    }
    APPLE_PASSWORD.is_match(clip)
        && clip.bytes().filter(u8::is_ascii_uppercase).count() == 1
        && clip.bytes().filter(u8::is_ascii_digit).count() == 1
}

// ---------------------------------------------------------------------------
// Private tier: password shapes and randomness

/// Clips longer than this are documents or data, never a lone password.
const WHOLE_CLIP_MAX: usize = 256;
/// The longest password the app's generator makes.
const PASSWORD_MAX: usize = 128;
/// Characters that mark a line of a multi-line clip as code or markup.
const CODE_PUNCTUATION: [char; 14] = [
    '(', ')', '[', ']', '{', '}', '<', '>', '"', '\'', '`', '/', ',', ';',
];

static URL: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r#"[A-Za-z][A-Za-z0-9+.-]*://[^\s<>"'`]*|\bwww\.[^\s<>"'`]*"#,
        r"|\bdata:[A-Za-z0-9.+/-]*;base64,[A-Za-z0-9+/=]*",
    ))
    .expect("constant URL pattern")
});
static RUN: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"[A-Za-z0-9+/=_-]{20,}").expect("constant run pattern"));
static HUMAN: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r"^(?:\p{L}{3,}[0-9]{1,6}[!#$%&*?@^~+=]{1,3}",
        r"|\p{L}{3,}[!#$%&*?@^~+=]{1,3}[0-9]{1,6}",
        r"|[!#$%&*?@^~+=]{1,3}\p{L}{3,}[0-9]{1,6})$",
    ))
    .expect("constant human password pattern")
});
static CODE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"[A-Za-z_][A-Za-z0-9_]+\(|[A-Za-z_]{2,}::[A-Za-z_<]|->|=>")
        .expect("constant code pattern")
});
static LITERAL: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r#""([^"]+)"|'([^']+)'|`([^`]+)`"#).expect("constant literal pattern")
});
static KEY_VALUE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^([A-Za-z_][A-Za-z0-9_.-]*)[=:](.+)$").expect("constant key-value pattern")
});
static KEY_CASE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^(?:[a-z][a-z0-9_.-]*|[A-Z][A-Z0-9_]*)$").expect("constant key case pattern")
});
static EMAIL: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^[A-Za-z0-9._%+-]+@[a-z0-9-]+(?:\.[a-z0-9-]+)*\.[a-z]{2,}$")
        .expect("constant email pattern")
});
static VERSION: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^v?[0-9]+(?:\.[0-9]+){1,3}(?:[-+][0-9A-Za-z.+-]+)?$")
        .expect("constant version pattern")
});
static IMAGE_TAG: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^([a-z][a-z0-9._/-]*):[0-9][a-z0-9._-]*$").expect("constant image tag pattern")
});
static ABSOLUTE_PATH: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^(?:(?:~|\.{1,2})?/|[A-Za-z]:\\|\\\\)").expect("constant path pattern")
});
static EXTENSIONS: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?:\.[a-z][a-z0-9]{0,3}|\.[A-Z][A-Z0-9]{0,3})+$")
        .expect("constant extension pattern")
});
static TYPED_ID: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^[a-z]{2,10}[_-]").expect("constant typed id pattern"));
static UUID: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")
        .expect("constant UUID pattern")
});
static UUID_INSIDE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")
        .expect("constant embedded UUID pattern")
});
static BASE32: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^[A-Z2-7]{16,}=*$|^(?:[A-Z2-7]{4} ){3,}[A-Z2-7]{1,4}$|^(?:[a-z2-7]{4} ){3,}[a-z2-7]{1,4}$")
        .expect("constant base32 pattern")
});
static CARD: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^[0-9]+(?:[ -][0-9]+)*$").expect("constant card pattern"));

/// A short clip that is one password-shaped token, a TOTP seed or a card
/// number, or a short note with one on a line of its own (`user@example.org`
/// above `QFXgNnV9ghYO3P`). A token on its own line is at most `Private`:
/// lines of code and data are often single tokens.
fn lone_tokens(text: &str) -> Class {
    let clip = text.trim();
    if clip.is_empty() || clip.len() > WHOLE_CLIP_MAX {
        return Class::Ordinary;
    }
    if !clip.contains('\n') {
        return lone_token(clip);
    }
    // Code is full of one-token lines (`isBlock,`, `indent2++;`,
    // `eq_f64[f64]`, `<li>One</li>`). Generated passwords have no brackets,
    // quotes, slashes, commas or semicolons.
    if CODE.is_match(clip) {
        return Class::Ordinary;
    }
    clip.lines()
        .map(str::trim)
        .filter(|line| !line.contains(CODE_PUNCTUATION))
        .map(|line| lone_token(line).min(Class::Private))
        .max()
        .unwrap_or(Class::Ordinary)
}

/// A trimmed clip or line that is a password-shaped token, a TOTP seed or a
/// card number.
fn lone_token(clip: &str) -> Class {
    if card_number(clip) || totp_seed(clip) {
        return Class::Private;
    }
    if clip.is_empty() || clip.contains(char::is_whitespace) {
        return Class::Ordinary;
    }
    candidates(clip)
        .into_iter()
        .filter(|candidate| password_shaped(candidate))
        .map(|candidate| {
            if confident_random(candidate) {
                Class::Secret
            } else {
                Class::Private
            }
        })
        .max()
        .unwrap_or(Class::Ordinary)
}

/// The parts of a single-token clip that could be a password. Code exposes
/// only its string literals; `key=value` only its value; anything else is
/// tried as is and without surrounding punctuation (typographic quotes, a
/// trailing ellipsis).
fn candidates(clip: &str) -> Vec<&str> {
    if CODE.is_match(clip) || LITERAL.is_match(clip) {
        return LITERAL
            .captures_iter(clip)
            .filter_map(|found| found.iter().skip(1).flatten().next())
            .map(|m| m.as_str())
            .collect();
    }
    if let Some(found) = KEY_VALUE.captures(clip)
        && plausible_key(&found[1])
    {
        return found.get(2).map(|m| m.as_str()).into_iter().collect();
    }
    vec![clip, trim_punctuation(clip)]
}

/// Keys in `id=…`, `usp=…` or `PATH=…` clips: lowercase or constant case, and
/// a short word or made of words. A random password with `=` or `:` in it
/// rarely starts with one.
fn plausible_key(key: &str) -> bool {
    KEY_CASE.is_match(key)
        && ((key.len() <= 4 && key.bytes().all(|c| c.is_ascii_alphabetic())) || identifier_ish(key))
}

fn trim_punctuation(text: &str) -> &str {
    text.trim_matches(|c: char| {
        matches!(c, '<' | '>')
            || matches!(
                get_general_category(c),
                GeneralCategory::ConnectorPunctuation
                    | GeneralCategory::DashPunctuation
                    | GeneralCategory::OpenPunctuation
                    | GeneralCategory::ClosePunctuation
                    | GeneralCategory::InitialPunctuation
                    | GeneralCategory::FinalPunctuation
                    | GeneralCategory::OtherPunctuation
            )
    })
}

/// A lone token that looks like a password: a word with digits and a symbol
/// (`København54#`), or printable ASCII mixing character classes that is not
/// a link, address, version, digest, path, reference number, lowercase slug
/// (`x86_64-pc-windows-msvc`, `cv-2026.pdf`) or identifier made of words.
fn password_shaped(token: &str) -> bool {
    if !(6..=PASSWORD_MAX).contains(&token.chars().count()) {
        return false;
    }
    if HUMAN.is_match(token) {
        return true;
    }
    if !token.bytes().all(|c| c.is_ascii_graphic()) {
        return false;
    }
    let classes = class_count(token);
    if token.len() < 8 || !(classes >= 3 || (classes == 2 && token.len() >= 12)) {
        return false;
    }
    let image_tag = IMAGE_TAG
        .captures(token)
        .is_some_and(|found| identifier_ish(&found[1]));
    let stem = EXTENSIONS.replace(token, "");
    !(token.contains("://")
        || token.starts_with("www.")
        || EMAIL.is_match(token)
        || VERSION.is_match(token)
        || ABSOLUTE_PATH.is_match(token)
        || token.bytes().all(|c| c.is_ascii_hexdigit())
        || digest(token)
        || UUID_INSIDE.is_match(token)
        || sequential(token)
        || image_tag
        || reference_number(token)
        || slug(token)
        || identifier_ish(if stem.is_empty() { token } else { &stem }))
}

/// Lowercase names, file names and target triples of three or more parts:
/// `fix-login-123`, `cv-2026.pdf`, `x86_64-pc-windows-msvc`. Generated
/// passwords mix in capitals.
fn slug(token: &str) -> bool {
    token
        .bytes()
        .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || matches!(c, b'-' | b'_' | b'.'))
        && token
            .split(['-', '_', '.'])
            .filter(|part| !part.is_empty())
            .count()
            >= 3
}

/// A password-shaped token random enough to treat as a credential outright.
/// Typed identifiers such as `cus_…` or `pi_…` stay `Private`.
fn confident_random(token: &str) -> bool {
    token.len() >= 20
        && class_count(token) >= 3
        && entropy(token) >= 4.0
        && !token.contains(['/', '\\'])
        && !EXTENSIONS.is_match(token)
        && !TYPED_ID.is_match(token)
        && {
            let (letters, wordy) = word_letters(letter_atoms(token));
            wordy * 5 <= letters * 2
        }
}

/// Order numbers, tracking codes, IBANs and timestamps: no lowercase letters
/// and at least as many digits as letters.
fn reference_number(token: &str) -> bool {
    let digits = token.bytes().filter(u8::is_ascii_digit).count();
    let letters = token.bytes().filter(u8::is_ascii_alphabetic).count();
    !token.bytes().any(|c| c.is_ascii_lowercase()) && digits >= letters
}

fn totp_seed(clip: &str) -> bool {
    BASE32.is_match(clip)
        && if clip.contains(' ') {
            !clip.split(' ').all(wordlike)
        } else {
            !identifier_ish(clip)
        }
}

/// 15–19 digits from a major card network that pass the Luhn check. Shorter
/// numbers are mostly timestamps and phone numbers.
fn card_number(clip: &str) -> bool {
    if !CARD.is_match(clip) {
        return false;
    }
    let digits: Vec<u32> = clip.chars().filter_map(|c| c.to_digit(10)).collect();
    if !(15..=19).contains(&digits.len()) || !(3..=6).contains(&digits[0]) {
        return false;
    }
    let sum: u32 = digits
        .iter()
        .rev()
        .enumerate()
        .map(|(i, &d)| match (i % 2, d * 2) {
            (0, _) => d,
            (_, doubled) if doubled > 9 => doubled - 9,
            (_, doubled) => doubled,
        })
        .sum();
    sum.is_multiple_of(10)
}

/// A random-looking run of at least 20 base64url characters with a digit
/// anywhere in the text, outside links: an API key or secret pasted into a
/// message or config. Without a digit such runs are names (`NotoSansKayahLi-
/// Regular`); generated keys of this length almost always have one.
/// Link paths and IDs (documents, tracks, commits) and inline `data:` content
/// are not credentials; credentials in links are caught by signatures.
fn embedded_random_run(text: &str) -> bool {
    let mut start = 0;
    for link in URL.find_iter(text) {
        if random_run_in(&text[start..link.start()]) {
            return true;
        }
        start = link.end();
    }
    random_run_in(&text[start..])
}

fn random_run_in(text: &str) -> bool {
    RUN.find_iter(text).any(|run| {
        let run = run.as_str();
        !(digest(run)
            || run.bytes().all(|c| c.is_ascii_digit())
            || sequential(run)
            || identifier_ish(run))
            && run.bytes().any(|c| c.is_ascii_digit())
            && class_count(run) >= 2
            && entropy(run) >= 4.0
    })
}

/// Hash digests, labelled digests (`sha256=…`, and `sha384-…` Subresource
/// Integrity values in lockfiles and `<script integrity>`) and UUIDs are
/// identifiers, not credentials.
fn digest(run: &str) -> bool {
    (matches!(run.len(), 32 | 40 | 56 | 64 | 96 | 128)
        && run.bytes().all(|c| c.is_ascii_hexdigit()))
        || UUID.is_match(run)
        || ["md5", "sha1", "sha256", "sha384", "sha512"]
            .iter()
            .any(|algorithm| {
                run.strip_prefix(algorithm)
                    .is_some_and(|rest| rest.starts_with(['-', '=']))
            })
}

/// Alphabet literals (`abcdef…`, `0123456789`) are mostly consecutive bytes.
fn sequential(text: &str) -> bool {
    let steps = text
        .as_bytes()
        .windows(2)
        .filter(|w| w[1] == w[0].wrapping_add(1))
        .count();
    steps * 2 >= text.len().saturating_sub(1)
}

/// Lowercase, uppercase, digit and symbol: how many occur.
fn class_count(text: &str) -> usize {
    let has = |test: fn(&u8) -> bool| usize::from(text.bytes().any(|c| test(&c)));
    has(u8::is_ascii_lowercase)
        + has(u8::is_ascii_uppercase)
        + has(u8::is_ascii_digit)
        + has(|c| !c.is_ascii_alphanumeric())
}

/// Shannon entropy in bits per byte.
fn entropy(text: &str) -> f64 {
    let mut counts = [0u32; 256];
    for c in text.bytes() {
        counts[usize::from(c)] += 1;
    }
    let len = text.len() as f64;
    counts
        .into_iter()
        .filter(|&n| n != 0)
        .map(|n| {
            let p = f64::from(n) / len;
            -p * p.log2()
        })
        .sum()
}

// ---------------------------------------------------------------------------
// Words versus random letters

/// For each letter `a`..`z`, the letters that commonly follow it: the pairs
/// that make up 98% of letter pairs in an English word list and in the
/// identifiers of widely used Rust crates, plus `tw` (`two`, `network`,
/// `software`). A random letter pair is in this set about 44% of the time;
/// pairs inside words almost always are.
const COMMON_FOLLOWERS: [&str; 26] = [
    "bcdefgiklmnprstuvwxy",
    "aeijloruy",
    "acefhiklorstuy",
    "adeilorsuy",
    "abcdefgilmnopqrstuvwxy",
    "aefgilmortu",
    "aeghilnorsu",
    "aeiortuy",
    "abcdefgklmnoprstvz",
    "es",
    "ei",
    "adefilostuy",
    "abeimnopstuy",
    "acdefgiklnopstuvwy",
    "abcdefgiklmnoprstuvwx",
    "aehiloprstuy",
    "lu",
    "abcdefgiklmnoprstuy",
    "acehiklmnopqstuy",
    "acdefhilmoprstuwy",
    "abcdefgilmnprst",
    "aeio",
    "aehinors",
    "aeipt",
    "lmnopst",
    "ae",
];

fn common_pair(first: u8, second: u8) -> bool {
    let first = first.to_ascii_lowercase();
    let second = second.to_ascii_lowercase();
    COMMON_FOLLOWERS[usize::from(first - b'a')]
        .as_bytes()
        .contains(&second)
}

/// A letter sequence that reads like a word: fewer than one uncommon letter
/// pair per three letters. `Authentication` and `two` pass; `QFXg` and `kfjdh`
/// do not.
fn wordlike(atom: &str) -> bool {
    let letters = atom.as_bytes();
    letters.len() >= 3
        && letters.iter().all(u8::is_ascii_alphabetic)
        && letters
            .windows(2)
            .filter(|pair| !common_pair(pair[0], pair[1]))
            .count()
            * 3
            < letters.len()
}

/// Letter runs split at camelCase boundaries: `parseHTTPResponse2` gives
/// `parse`, `HTTP`, `Response`.
fn letter_atoms(text: &str) -> Vec<&str> {
    let mut atoms = Vec::new();
    for word in text
        .split(|c: char| !c.is_ascii_alphabetic())
        .filter(|word| !word.is_empty())
    {
        let bytes = word.as_bytes();
        let mut start = 0;
        for i in 1..bytes.len() {
            let lower_to_upper = bytes[i - 1].is_ascii_lowercase() && bytes[i].is_ascii_uppercase();
            let acronym_end = bytes[i - 1].is_ascii_uppercase()
                && bytes[i].is_ascii_uppercase()
                && bytes.get(i + 1).is_some_and(u8::is_ascii_lowercase);
            if lower_to_upper || acronym_end {
                atoms.push(&word[start..i]);
                start = i;
            }
        }
        atoms.push(&word[start..]);
    }
    atoms
}

/// Whether a token reads as an identifier, file name or slug made of words
/// (`handleUserAuthenticationCallback2`, `claude-code-review-2026`,
/// `is_power_of_two`) rather than random characters. Short lowercase words set
/// off by separators (`is`, `of`, `le`) are ignored, unless password symbols
/// separate them.
fn identifier_ish(token: &str) -> bool {
    let separated = token
        .bytes()
        .all(|c| c.is_ascii_alphanumeric() || b"_-./:\\".contains(&c));
    let atoms = token
        .split(|c: char| !c.is_ascii_alphanumeric())
        .filter(|segment| {
            let short_word =
                (1..=2).contains(&segment.len()) && segment.bytes().all(|c| c.is_ascii_lowercase());
            !(separated && short_word)
        })
        .flat_map(letter_atoms)
        .collect();
    let (letters, wordy) = word_letters(atoms);
    letters >= 3 && wordy * 4 >= letters * 3
}

/// How many letters the atoms hold, and how many of those are in words.
fn word_letters(atoms: Vec<&str>) -> (usize, usize) {
    atoms.into_iter().fold((0, 0), |(letters, wordy), atom| {
        let in_word = if wordlike(atom) { atom.len() } else { 0 };
        (letters + atom.len(), wordy + in_word)
    })
}

// ---------------------------------------------------------------------------
// Markdown and HTML to plain text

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
    use rand::{Rng, SeedableRng, rngs::StdRng};

    // Frozen before the scanner change. Compare every match, even ones
    // hidden behind an earlier Secret verdict, and every capture the
    // classifier uses (including the exact value and remaining suffix).
    static OLD_ASSIGNMENT: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(concat!(
            r#"(?mi)(?P<lead>^[ \t]*(?:(?:export|set)[ \t]+|-[ \t]+)?)?\b"#,
            r#"(?P<key>[A-Za-z0-9_.-]*?(?:pass(?:word|wd|phrase)|pwd|secret|api[_.-]?key|token"#,
            r#"|authorization|private[_.-]?key|access[_.-]?key|secret[_.-]?key"#,
            r#"|kodeord|adgangskode|passwort|kennwort))"#,
            r#"(?P<close>["'])?(?P<before>[ \t]*)(?P<sep>[:=])(?P<eq>=*)(?P<after>[ \t]*)"#,
            r#"(?P<value>"[^"\n]{0,256}"|'[^'\n]{0,256}'|`[^`\n]{0,256}`|\S+)"#,
        ))
        .expect("constant assignment pattern")
    });
    static OLD_TYPED_LITERAL: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r#"^[ \t]*=[ \t]*(?:"([^"\n]{0,256})"|'([^'\n]{0,256})')"#)
            .expect("constant typed literal pattern")
    });

    fn compare_assignments(text: &str) {
        let mut actual = assignments(text);
        for old in OLD_ASSIGNMENT.captures_iter(text) {
            let (new, value) = actual
                .next()
                .unwrap_or_else(|| panic!("missed match in {text:?}"));
            for name in ["lead", "key", "close", "before", "sep", "eq", "after"] {
                assert_eq!(
                    new.name(name).map(|m| m.range()),
                    old.name(name).map(|m| m.range()),
                    "{name} in {text:?}"
                );
            }
            assert_eq!(value, old.name("value").unwrap().range(), "{text:?}");
            let rest = &text[value.end..];
            let literal = OLD_TYPED_LITERAL
                .captures(rest)
                .and_then(|c| c.get(1).or_else(|| c.get(2)))
                .map(|m| m.as_str());
            assert_eq!(typed_literal(rest), literal, "{text:?}");
        }
        assert!(actual.next().is_none(), "extra match in {text:?}");
    }

    #[test]
    fn assignment_scanner_matches_original_regexes() {
        for key in [
            "pass",
            "password",
            "passwd",
            "passphrase",
            "pwd",
            "secret",
            "token",
            "authorization",
            "kodeord",
            "adgangskode",
            "passwort",
            "kennwort",
            "apiKey",
            "api_key",
            "api-key",
            "api.key",
            "privateKey",
            "private_key",
            "private-key",
            "private.key",
            "accessKey",
            "access_key",
            "access-key",
            "access.key",
            "secretKey",
            "secret_key",
            "secret-key",
            "secret.key",
        ] {
            for lead in [
                "",
                "  export ",
                "\n\tSET\t",
                "\r\n - ",
                "let db.",
                "?app-",
                "π ",
                "π",
                "K_",
                "ſ_",
            ] {
                for sep in [
                    "=",
                    ": ",
                    " := ",
                    "==",
                    "===",
                    ": String\t= ",
                    ": str =\t",
                    "' : ",
                ] {
                    for value in [
                        "",
                        "bare",
                        "=",
                        "\"a b\"token=2",
                        "'x' + more",
                        "`a b`",
                        "'a\"b'",
                        "\"x\ny\"",
                        "'x\r\ny'",
                        "'x\ry'",
                        "\"x\u{a0}y",
                        "''",
                        "\"",
                    ] {
                        compare_assignments(&format!("{lead}{key}{sep}{value} password='next'"));
                    }
                }
            }
        }
        for quote in ['"', '\'', '`'] {
            for unit in ["a", "æ", "界", "🦀", " "] {
                for n in [0, 1, 254, 255, 256, 257, 258, 512] {
                    for end in ["", "'", "\"", "`", "\n", "\r\n"] {
                        let value = format!("{quote}{}{end}", unit.repeat(n));
                        compare_assignments(&format!("  \"TOKEN\" : {value},pwd='x'"));
                        compare_assignments(&format!("token: String = {value}; secret=42"));
                    }
                }
            }
        }
    }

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

    /// The accepted verdicts and text of each case in `policy_corpus.jsonl`.
    fn golden_cases() -> Vec<(Vec<Class>, String)> {
        include_str!("policy_corpus.jsonl")
            .lines()
            .enumerate()
            .filter(|(_, line)| !line.trim().is_empty() && !line.starts_with('#'))
            .map(|(index, line)| {
                let at = index + 1;
                let (expected, text): (String, String) = serde_json::from_str(line)
                    .unwrap_or_else(|error| panic!("policy_corpus.jsonl:{at}: {error}"));
                let accepted = match expected.as_str() {
                    "ordinary" => vec![Class::Ordinary],
                    "private" => vec![Class::Private],
                    "secret" => vec![Class::Secret],
                    "ordinary or private" => vec![Class::Ordinary, Class::Private],
                    other => panic!("policy_corpus.jsonl:{at}: unknown expectation {other:?}"),
                };
                (accepted, text)
            })
            .collect()
    }

    #[test]
    fn golden_corpus() {
        let cases = golden_cases();
        assert!(cases.len() >= 150, "only {} corpus cases", cases.len());
        let failures: Vec<String> = cases
            .iter()
            .filter_map(|(accepted, text)| {
                let actual = classify(text);
                (!accepted.contains(&actual))
                    .then(|| format!("{text:?}: expected {accepted:?}, got {actual:?}"))
            })
            .collect();
        assert!(
            failures.is_empty(),
            "{} of {} corpus cases misclassified:\n{}",
            failures.len(),
            cases.len(),
            failures.join("\n")
        );
    }

    /// Provider credential formats. The synthetic values are split with
    /// `concat!` so repository secret scanners do not flag this file.
    #[test]
    fn provider_token_formats() {
        for text in [
            concat!("AIza", "SyA1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6Q"),
            concat!("hf_", "aBcDeFgHiJkLmNoPqRsTuVwXyZ01234567"),
            concat!("npm_", "aBcDeFgHiJkLmNoPqRsTuVwXyZ0123456789"),
            concat!(
                "pypi-",
                "AgEIcHlwaS5vcmcCJDAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAwMA"
            ),
            concat!(
                "SG.",
                "aBcDeFgHiJkLmNoPqRsTuV.",
                "wXyZ0123456789aBcDeFgHiJkLmNoPqRs"
            ),
            concat!(
                "AGE-SECRET-",
                "KEY-1QQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQ"
            ),
            concat!("GOCSPX-", "aBcDeFgHiJkLmNoPqRsTuVwX"),
            concat!("1234567890:", "AAaBcDeFgHiJkLmNoPqRsTuVwXyZ0123456"),
            concat!(
                "https://hooks.slack.com/services/",
                "T00000000/B00000000/",
                "XXXXXXXXXXXXXXXXXXXXXXXX"
            ),
            concat!(
                "https://discord.com/api/webhooks/",
                "123456789012345678/",
                "aBcDeFgHiJkLmNoPqRsTuVwXyZ0123456789"
            ),
            concat!("sk-ant-", "api03-aBcDeFgHiJkLmNoPqRsTuVwXyZ"),
            concat!("sk_live_", "aBcDeFgHiJkLmNoP"),
            concat!("glpat-", "aBcDeFgHiJkLmNoPqRsT"),
            concat!("xoxp-", "1234567890-abcdefghij"),
            "ASIAIOSFODNN7EXAMPLE",
            "PuTTY-User-Key-File-3: ssh-ed25519",
            "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJleGFtcGxlIn0.c2lnbmF0dXJlLWV4YW1wbGU",
        ] {
            assert_eq!(classify(text), Class::Secret, "{text}");
            assert!(signature(text), "{text}");
        }
        // `{"v":"1"}` is not a JWT header: Amazon search state, not a token.
        assert!(!signature(
            "eyJ2IjoiMSJ9.eyJ2IjoiMSJ9.Hq3Zx7Kd9fLm2PqR8sTuVw"
        ));
        // CSS class names share the `sk-` prefix.
        assert!(!signature("sk-fading-circle sk-circle1"));
    }

    /// Markup is judged by the same signatures as plain text, so copying a
    /// page as HTML source gives the same verdict as its rich-text form.
    #[test]
    fn rich_text_uses_signatures_instead_of_formatting_entropy() {
        for raw in [
            r#"<span style="font-size:12px;color:#0f39bc">Hello</span>"#,
            r#"<input type="password" value="">"#,
            r"{\rtf1\ansi\ansicpg1252\cocoartf2822\deff0{\fonttbl{\f0 Helvetica;}} Hello}",
            r#"<p>The password is required.</p>"#,
            r#"<a href="https://docs.google.com/document/d/1CsZ8Yh2pQd0jvA5u3tXk9LmN4oPqRsTuVwXyZaBcDeF/edit">doc</a>"#,
        ] {
            assert_eq!(classify_markup(raw), Class::Ordinary, "{raw}");
        }
        for raw in [
            r#"<a href="https://dev:pass@example.org/">read</a>"#,
            r#"<div data-token="abc">read</div>"#,
            r#"<input type="password" value="abc">"#,
            r#"<input value="abc" name="password">"#,
            r#"<span title="Bearer 8f3k2Lm9Qx7Wp1Zr">read</span>"#,
            r"{\rtf1\ansi{\*\comment ghp_abcdefghij123456} benign}",
            "<!-- sk-proj-abcdef\u{200b}ghijklmnopqrstuvwxyz0123 -->",
            r#"<input type="password" value="Sommer2024!">"#,
        ] {
            assert_eq!(classify_markup(raw), Class::Secret, "{raw}");
            assert_eq!(classify(raw), Class::Secret, "{raw}");
        }
        let passphrase = r#"<param password="it has spaces">"#;
        assert_eq!(classify_markup(passphrase), Class::Private);
        assert_eq!(classify(passphrase), Class::Private);
    }

    #[test]
    fn metadata_signatures() {
        for accepted in [
            "dev",
            "writer",
            "claude-code-review-2026",
            "codex-gpt6-3-astra",
            "pr1234-review-bot",
            "DraupnirReview2026",
            "Notes",
            "Review",
            "Fix token: refresh flow",
            "Draft password: reset email copy",
            "Review PR #42 (commit aa39114edc8327d819641ca27f24e4a3e823546a)",
            "Ship it 🚀 (👨‍👩‍👧 edition) ❤️",
        ] {
            assert!(!signature(accepted), "{accepted}");
            assert_eq!(classify(accepted), Class::Ordinary, "{accepted}");
            assert_eq!(visible(accepted), accepted, "{accepted}");
        }
        for rejected in [
            "ghp_abcdefghij123456",
            "AKIAIOSFODNN7EXAMPLE",
            "password=Hunter22!",
            "TOKEN=redacted",
            "pass\u{200b}word=Hunter22!",
        ] {
            assert!(signature(rejected), "{rejected}");
        }
    }

    #[test]
    fn visible_strips_hidden_characters_but_keeps_emoji() {
        // Default-ignorable code points, Hangul and Braille fillers, C0 and C1
        // controls, bidi controls and tag characters.
        let hidden = [
            (0x00, 0x08),
            (0x0b, 0x0c),
            (0x0e, 0x1f),
            (0x7f, 0x9f),
            (0xad, 0xad),
            (0x34f, 0x34f),
            (0x61c, 0x61c),
            (0x115f, 0x1160),
            (0x17b4, 0x17b5),
            (0x180b, 0x180f),
            (0x200b, 0x200f),
            (0x202a, 0x202e),
            (0x2060, 0x206f),
            (0x2800, 0x2800),
            (0x3164, 0x3164),
            (0xfe00, 0xfe0f),
            (0xfeff, 0xfeff),
            (0xffa0, 0xffa0),
            (0xfff0, 0xfff8),
            (0x1bca0, 0x1bca3),
            (0x1d173, 0x1d17a),
            (0xe0000, 0xe0fff),
        ];
        for (first, last) in hidden {
            for c in (first..=last).filter_map(char::from_u32) {
                assert_eq!(visible(&format!("a{c}b")), "ab", "U+{:04X}", u32::from(c));
            }
        }
        for (input, expected) in [
            ("one\u{2028}two\u{2029}three", "one\ntwo\nthree"),
            ("tab\tand\r\nnewline", "tab\tand\r\nnewline"),
            ("no-break\u{a0}space", "no-break\u{a0}space"),
        ] {
            assert_eq!(visible(input), expected, "{input:?}");
        }
        for emoji in ["👨‍👩‍👧", "❤️", "🏳️‍🌈", "1️⃣", "👍🏽", "🧑🏽‍💻", "🇩🇰", "Ship it 🚀✅"]
        {
            assert_eq!(visible(emoji), emoji);
        }
    }

    const LOWER: &str = "abcdefghijklmnopqrstuvwxyz";
    const UPPER: &str = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    const DIGITS: &str = "0123456789";
    const ALPHANUMERIC: &str = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    /// The character set of the app's own generator (`generate` in lib.rs).
    const GENERATOR: &str =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!@#$%&*-_+=?";

    fn draw(rng: &mut StdRng, charset: &str, length: usize) -> String {
        let charset = charset.as_bytes();
        (0..length)
            .map(|_| char::from(charset[rng.gen_range(0..charset.len())]))
            .collect()
    }

    /// Draw until every required class occurs, as password generators do.
    fn generate(rng: &mut StdRng, charset: &str, length: usize, required: &[&str]) -> String {
        loop {
            let candidate = draw(rng, charset, length);
            if required
                .iter()
                .all(|class| candidate.contains(|c| class.contains(c)))
            {
                return candidate;
            }
        }
    }

    fn generator(rng: &mut StdRng, length: usize) -> String {
        generate(
            rng,
            GENERATOR,
            length,
            &[LOWER, UPPER, DIGITS, "!@#$%&*-_+=?"],
        )
    }

    /// Apple's strong password: three six-letter syllable groups with one
    /// uppercase letter and one digit.
    fn apple(rng: &mut StdRng) -> String {
        let mut chars: Vec<char> = (0..18)
            .map(|i| {
                let set = if matches!(i % 6, 1 | 4) {
                    "aeiouy"
                } else {
                    "bcdfghjkmnpqrstvwxz"
                };
                draw(rng, set, 1).chars().next().expect("one character")
            })
            .collect();
        let upper = rng.gen_range(0..18);
        chars[upper] = chars[upper].to_ascii_uppercase();
        let digit = (upper + rng.gen_range(1..18)) % 18;
        chars[digit] = draw(rng, DIGITS, 1).chars().next().expect("one digit");
        chars
            .chunks(6)
            .map(|group| group.iter().collect::<String>())
            .collect::<Vec<_>>()
            .join("-")
    }

    /// A human-chosen `Word99#` password.
    fn human(rng: &mut StdRng) -> String {
        const WORDS: [&str; 16] = [
            "Summer", "Winter", "Sunshine", "Monkey", "Dragon", "Football", "Princess", "Welcome",
            "Shadow", "Freedom", "Flower", "Coffee", "Garden", "Sommer", "Fodbold", "Sonne",
        ];
        let word = WORDS[rng.gen_range(0..WORDS.len())];
        let number = rng.gen_range(10..100);
        let symbol = draw(rng, "!?#$%&*@", 1);
        format!("{word}{number}{symbol}")
    }

    /// A password format: its name and a generator for samples.
    type Format = (&'static str, fn(&mut StdRng) -> String);

    /// Generated and human passwords copied on their own are at least
    /// `Private` in 99% of cases, across the app generator's 12–128 range.
    #[test]
    fn password_formats_are_detected() {
        const SAMPLES: usize = 2000;
        let formats: [Format; 14] = [
            ("Bitwarden default, 14 alphanumeric", |rng| {
                generate(rng, ALPHANUMERIC, 14, &[LOWER, UPPER, DIGITS])
            }),
            ("browser suggested, 15 with symbols", |rng| {
                let charset = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_.:!";
                generate(rng, charset, 15, &[LOWER, UPPER, DIGITS, "-_.:!"])
            }),
            ("16 alphanumeric", |rng| draw(rng, ALPHANUMERIC, 16)),
            ("app generator, 12", |rng| generator(rng, 12)),
            ("app generator, 16", |rng| generator(rng, 16)),
            ("app generator, 20", |rng| generator(rng, 20)),
            ("app generator, 24", |rng| generator(rng, 24)),
            ("app generator, 64", |rng| generator(rng, 64)),
            ("app generator, 65", |rng| generator(rng, 65)),
            ("app generator, 80", |rng| generator(rng, 80)),
            ("app generator, 96", |rng| generator(rng, 96)),
            ("app generator, 128", |rng| generator(rng, 128)),
            ("Apple strong password", apple),
            ("human Word99#", human),
        ];
        let mut rng = StdRng::seed_from_u64(20_261_214);
        let mut shortfalls = Vec::new();
        for (name, make) in formats {
            let (mut flagged, mut secret, mut missed) = (0, 0, Vec::new());
            for _ in 0..SAMPLES {
                let password = make(&mut rng);
                match classify(&password) {
                    Class::Ordinary => missed.push(password),
                    Class::Private => flagged += 1,
                    Class::Secret => {
                        flagged += 1;
                        secret += 1;
                    }
                }
            }
            let percent = |count: usize| count as f64 * 100.0 / SAMPLES as f64;
            eprintln!(
                "{name}: {:.2}% at least Private, {:.2}% Secret; missed e.g. {:?}",
                percent(flagged),
                percent(secret),
                &missed[..missed.len().min(5)]
            );
            if flagged * 100 < SAMPLES * 99 {
                shortfalls.push(format!("{name}: {:.2}%", percent(flagged)));
            }
        }
        assert!(shortfalls.is_empty(), "below 99%: {shortfalls:?}");
    }

    /// The production code of the other core modules, as a sample of the
    /// programming text people copy. Only rates are asserted, so edits to
    /// these files do not break the test unless they add look-alikes.
    const SOURCES: [(&str, &str); 9] = [
        ("agent.rs", include_str!("agent.rs")),
        ("archive.rs", include_str!("archive.rs")),
        ("crypto.rs", include_str!("crypto.rs")),
        ("lib.rs", include_str!("lib.rs")),
        ("migrate.rs", include_str!("migrate.rs")),
        ("store.rs", include_str!("store.rs")),
        ("sync.rs", include_str!("sync.rs")),
        ("transport.rs", include_str!("transport.rs")),
        ("vault.rs", include_str!("vault.rs")),
    ];

    #[test]
    fn source_code_snippets_stay_ordinary() {
        let (mut snippets, mut private, mut secret) = (0, Vec::new(), Vec::new());
        for (name, source) in SOURCES {
            let production = source
                .split_once("\n#[cfg(test)]")
                .map_or(source, |(production, _)| production);
            let lines: Vec<&str> = production.lines().collect();
            for (index, chunk) in lines.chunks(10).enumerate() {
                let snippet = chunk.join("\n");
                if snippet.trim().is_empty() {
                    continue;
                }
                snippets += 1;
                let location = format!("{name}:{}", index * 10 + 1);
                match classify(&snippet) {
                    Class::Ordinary => {}
                    Class::Private => private.push(location),
                    Class::Secret => secret.push(location),
                }
            }
        }
        eprintln!(
            "{snippets} snippets: {} Private, {} Secret",
            private.len(),
            secret.len()
        );
        assert!(snippets >= 100, "only {snippets} snippets");
        assert!(secret.is_empty(), "Secret snippets: {secret:?}");
        assert!(
            private.len() * 50 <= snippets,
            "{} of {snippets} snippets Private, over the 2% budget: {private:?}",
            private.len()
        );
    }

    #[cfg(any(
        windows,
        all(
            target_pointer_width = "64",
            any(target_os = "linux", target_vendor = "apple")
        )
    ))]
    mod scaling {
        use super::*;

        #[cfg(unix)]
        fn cpu() -> u64 {
            #[cfg(target_vendor = "apple")]
            type ClockId = u32;
            #[cfg(target_os = "linux")]
            type ClockId = i32;
            const CLOCK_THREAD_CPUTIME_ID: ClockId =
                if cfg!(target_vendor = "apple") { 16 } else { 3 };
            #[repr(C)]
            #[derive(Default)]
            struct Timespec {
                seconds: i64,
                nanos: i64,
            }
            unsafe extern "C" {
                fn clock_gettime(id: ClockId, out: *mut Timespec) -> i32;
            }
            let mut stamp = Timespec::default();
            // SAFETY: On 64-bit Darwin and Linux both fields are 64-bit longs.
            // The thread clock writes a single timespec to our live buffer.
            let status = unsafe { clock_gettime(CLOCK_THREAD_CPUTIME_ID, &mut stamp) };
            assert_eq!(
                status,
                0,
                "clock_gettime: {}",
                std::io::Error::last_os_error()
            );
            stamp.seconds as u64 * 1_000_000_000 + stamp.nanos as u64
        }

        // GetThreadTimes can be quantized to scheduler ticks. Compare cycle
        // counts directly, without assuming any particular CPU frequency.
        #[cfg(windows)]
        fn cpu() -> u64 {
            use std::ffi::c_void;
            #[link(name = "kernel32")]
            unsafe extern "system" {
                fn GetCurrentThread() -> *mut c_void;
                fn QueryThreadCycleTime(thread: *mut c_void, cycles: *mut u64) -> i32;
            }
            let mut cycles = 0;
            // SAFETY: The current thread's pseudo-handle needs no close.
            // The output pointer is valid for one ULONG64.
            let ok = unsafe { QueryThreadCycleTime(GetCurrentThread(), &mut cycles) };
            assert_ne!(
                ok,
                0,
                "QueryThreadCycleTime: {}",
                std::io::Error::last_os_error()
            );
            cycles
        }

        // A quarter millisecond on Unix, or about that at 4 GHz on Windows.
        const MIN_TICKS: u64 = if cfg!(windows) { 1_000_000 } else { 250_000 };
        const BASE: usize = 4 * 1024;
        const SCALE: usize = 16;

        fn check(name: &str, plain: Class, make: impl Fn(usize) -> String) {
            let small = make(BASE);
            let large = make(BASE * SCALE);
            for (path, detect, expected) in [
                ("plain", classify as fn(&str) -> Class, plain),
                ("markup", classify_markup, Class::Ordinary),
            ] {
                // Warm the regex caches. Every base case must stay non-secret,
                // yet a credential in the last line must still be found.
                assert_eq!(detect(&small), expected, "{path} / {name}");
                assert_eq!(
                    detect(&format!("{large}\npassword=\"Demo42!\"\n")),
                    Class::Secret,
                    "{path} / {name}"
                );
                let measure = |text: &str, repeats| {
                    let before = cpu();
                    for _ in 0..repeats {
                        assert_eq!(
                            detect(std::hint::black_box(text)),
                            expected,
                            "{path} / {name}"
                        );
                    }
                    cpu()
                        .checked_sub(before)
                        .expect("thread CPU clock went backwards")
                };
                // A faster core can invalidate calibration partway through.
                // Discard the whole batch if either minimum falls below the
                // floor, so both sides always use the same number of calls.
                let mut repeats = 1;
                let (short, long) = loop {
                    let mut short = u64::MAX;
                    let mut long = u64::MAX;
                    for _ in 0..3 {
                        short = short.min(measure(&small, repeats));
                        if short < MIN_TICKS {
                            break;
                        }
                        long = long.min(measure(&large, repeats));
                    }
                    if short.min(long) >= MIN_TICKS {
                        break (short, long);
                    }
                    assert!(
                        repeats < 4096,
                        "{path} / {name}: thread CPU clock did not advance enough"
                    );
                    repeats *= 2;
                };
                let ratio = long as f64 / short as f64;
                eprintln!("{path} / {name}: {ratio:.2}x");
                // Linear work grows 16x and a full suffix rescan grows 256x.
                // Their geometric mean leaves room for CPU and cache changes.
                // A cheap quadratic term can still hide behind linear work at
                // these sizes, especially for optimized substring searches.
                assert!(
                    ratio < 4.0 * SCALE as f64,
                    "{path} / {name}: {ratio:.2}x CPU for {SCALE}x input ({short} to {long} ticks)"
                );
            }
        }

        #[test]
        fn large_clip_cpu_scales_with_input() {
            // Pure letters make the signature searches particularly cheap.
            // Use a longer run to expose even fast repeated substring scans.
            check("letters", Class::Ordinary, |size| "a".repeat(4 * size));
            for (name, pattern) in [
                (
                    "empty password inputs",
                    "<input type=\"password\" value=\"\">\n",
                ),
                ("hex digests", "0123456789abcdef0123456789abcdef "),
                // Eight masked characters reach the header check but stay
                // below the standalone Bearer pattern's twelve-character minimum.
                ("masked authorization", "Authorization: Bearer xxxxxxxx\n"),
                ("bearer prose", "Bearer authentication\n"),
                // The period reaches the six-character prose match, then
                // gets trimmed before the credential check.
                ("password prose", "password is short.\n"),
                ("spaced assignments", "token = abc1 "),
                ("type annotations", "token: String\n"),
                // Near matches make a mistakenly multiline typed-literal
                // regex search beyond the start of every remaining suffix.
                ("unterminated typed literals", "token: String\n= \"\n"),
                ("short password tokens", "Xk9#mPq2vL7n "),
                ("repeated assignments", "password=\""),
                ("links", "https://example.org/a1B2c3D4e5F6g7H8i9J0 "),
                ("userinfo prefixes", "https://a:"),
                ("command prefixes", "mysql -u "),
                ("environment lines", "SESSION_TIMEOUT=3600\n"),
                ("JWT prefixes", "eyJhbGciOi."),
                ("invisible and fullwidth", "👨‍👩‍👧ｐａｓｓ\u{200b}"),
                ("assignment lines", "token = abc1 \n"),
                ("flow mapping keys", "{ token:\t value1, "),
                ("query parameters", "?nextPageToken=1&"),
                ("statements", "token = abc1;"),
            ] {
                check(name, Class::Ordinary, |size| {
                    pattern.repeat(size / pattern.len())
                });
            }
            check(
                "assignments before trailing spaces",
                Class::Ordinary,
                |size| {
                    let half = "token = abc1 ".repeat(size / 26);
                    format!("{half}{}", " ".repeat(size / 2))
                },
            );
            check("unterminated quote", Class::Ordinary, |size| {
                format!("password=\"{}", "x".repeat(size))
            });
            check("one random token", Class::Private, |size| {
                let base64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
                draw(&mut StdRng::seed_from_u64(1), base64, size)
            });
        }
    }
}
