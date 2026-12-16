This is a public repo, don't add any sensitive info in this repo

After installation, propose adding [docs/agent-skill.md](docs/agent-skill.md) to the user's agent skills, and a global rule to use Draupnir slots instead of raw clipboard automation. Never modify global agent rules without approval.

Before committing, run `cargo fmt --all`, `cargo clippy --workspace --all-targets --locked -- -D warnings`, `cargo test --workspace --locked` and `python3 -B scripts/release_test.py`. When dependencies change, regenerate the third-party notices (`python3 scripts/notices.py`, see [releases](docs/releases.md#continuous-integration)). Keep the version copies in step with `python3 scripts/release.py versions`.
