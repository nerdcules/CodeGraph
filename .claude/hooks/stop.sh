#!/usr/bin/env bash
# Crew stop gate (Stop and SubagentStop): if code changed (uncommitted, or committed on this branch vs the
# base branch), the session may only stop with a warning-free build and green tests. Exit 2 sends the
# failure back to the agent so it keeps working. Loop guard: a second stop attempt in a row is let through.
# Stop checks the project directory. SubagentStop checks the subagent's cwd, which must be its git
# worktree under .claude/worktrees/; anything else fails closed rather than checking the wrong tree.
# Ported from Kiln (.claude/hooks/stop.sh), December 2026.
set -u
input="$(cat)"

if printf '%s' "$input" | grep -Eq '"stop_hook_active"[[:space:]]*:[[:space:]]*true'; then
  exit 0
fi

dir="${CLAUDE_PROJECT_DIR:-.}"
if printf '%s' "$input" | grep -Eq '"hook_event_name"[[:space:]]*:[[:space:]]*"SubagentStop"'; then
  # JSON-escaped Windows path (C:\\dev\\...) -> C:/dev/...
  dir="$(printf '%s' "$input" | sed -n 's/.*"cwd"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n 1 | sed 's/\\\\/\//g')"
  case "$dir" in
    */.claude/worktrees/*) ;;
    *)
      echo "Crew stop gate: SubagentStop cwd '$dir' is not an agent worktree under .claude/worktrees/; cannot check the subagent's work." >&2
      exit 2
      ;;
  esac
fi

if ! cd "$dir" || ! cd "$(git rev-parse --show-toplevel)"; then
  echo "Crew stop gate: cannot enter the git checkout at $dir." >&2
  exit 2
fi

# The commands live in .claude/crew.env (owner-only). Without it, the .NET defaults below apply.
CREW_BUILD="dotnet build -nologo -v q -warnaserror"
CREW_TEST="dotnet test --no-build -nologo"
CREW_BASE_BRANCH="main"
if [ -f .claude/crew.env ]; then
  # shellcheck disable=SC1091
  if ! . ./.claude/crew.env; then
    echo "Crew stop gate: .claude/crew.env could not be read." >&2
    exit 2
  fi
fi
base="$CREW_BASE_BRANCH"

patterns=('*.cs' '*.csproj' '*.props' '*.targets' '*.sln' '*.slnx' '*.editorconfig' '*.globalconfig' 'global.json' '*.rsp')
changed="$(git status --porcelain -- "${patterns[@]}"; git diff --name-only "$base"...HEAD -- "${patterns[@]}" 2>/dev/null)"
[ -z "$changed" ] && exit 0

if ! out="$(bash -c "$CREW_BUILD" 2>&1)"; then
  { echo "Build failed (zero warnings required). Fix before stopping:"; printf '%s\n' "$out" | grep -E 'error|warning' | sort -u | head -20; } >&2
  exit 2
fi

if ! out="$(bash -c "$CREW_TEST" 2>&1)"; then
  { echo "Tests failed. Fix before stopping:"; printf '%s\n' "$out" | grep -E 'Failed |Failed!|error' | head -20; } >&2
  exit 2
fi

exit 0
