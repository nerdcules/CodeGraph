# CodeGraph

Compiler-accurate code graphs for AI agents: extractors index a codebase into SQLite, and an MCP server and a CLI answer questions about symbols, callers and impact. The project is in `codegraph/`; start with `codegraph/README.md`.

- Solution: `codegraph/CodeGraph.slnx` (.NET). The VS Code extension in `codegraph/vscode-extension` has its own npm tests.
- CI: `.github/workflows/ci.yml` builds with `-warnaserror` and runs every test.

@CLAUDE.crew.md
