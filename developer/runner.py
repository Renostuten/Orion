"""Trusted sandbox entry points. The host never extracts candidate files."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tarfile

WORK = Path("/work/repo")
SUBMISSION = Path("/submission/repo")
CANDIDATE = Path("/tmp/candidate")
BASE = Path("/opt/baseline")
PG = sorted(Path("/usr/lib/postgresql").glob("*/bin"))[-1]
DB = "Host=127.0.0.1;Port=55432;Database=postgres;Username=orion-dev;Timeout=3"
LOG_LIMIT = 22000
PATCH_LIMIT = 1200000


def git(path, *args):
    return subprocess.check_output(["git", "-C", path, *args], stderr=subprocess.PIPE)


def prepare(path):
    path.mkdir()
    with tarfile.open(fileobj=sys.stdin.buffer, mode="r|") as archive:
        archive.extractall(path, filter="data")
    git(path, "init", "--quiet")
    git(path, "add", "--force", "--all")
    git(path, "-c", "user.name=ORION", "-c", "user.email=orion@localhost",
        "-c", "core.hooksPath=/dev/null", "commit", "--quiet", "--allow-empty", "-m", "Starting snapshot")
    if path == WORK:
        dependencies(path)


def dependencies(path):
    if (path / "web/package-lock.json").is_file():
        shutil.copytree("/opt/web-deps", path / "web/node_modules", symlinks=True, dirs_exist_ok=True)


def paths(root):
    for current, dirs, files in os.walk(root):
        dirs[:] = [part for part in dirs if part not in (".git", "node_modules", "obj", "bin", "dist", "TestResults")
                   or (Path(current) / part).is_symlink()]
        for name in dirs + files:
            path = Path(current) / name
            relative = path.relative_to(root)
            if path.is_symlink() or not (path.is_file() or path.is_dir()):
                yield relative, False
            elif path.is_file():
                yield relative, True


def capture():
    for entry in CANDIDATE.iterdir():
        if entry.name == ".git":
            continue
        if entry.is_dir():
            shutil.rmtree(entry)
        else:
            entry.unlink()
    # os.walk follows a symlink supplied as its starting directory.
    # Require a directory on the workspace mount before walking the submission.
    root_valid = not SUBMISSION.is_symlink() and SUBMISSION.is_dir()
    prohibited = [] if root_valid else ["workspace root"]
    manifest = []
    size = 0
    for relative, regular in paths(SUBMISSION) if root_valid else ():
        if not regular or len(str(relative)) > 400 or any(ord(i) < 32 for i in str(relative)):
            prohibited.append(str(relative))
            continue
        source = SUBMISSION / relative
        size += source.stat().st_size
        if size > 40 * 1024 * 1024:
            raise ValueError("Submission artifact exceeds 40 MiB")
        output = CANDIDATE / relative
        output.parent.mkdir(exist_ok=True, parents=True)
        mode = 0o755 if source.stat().st_mode & stat.S_IXUSR else 0o644
        digest = hashlib.sha256()
        with source.open("rb") as original, output.open("wb") as copy:
            while block := original.read(65536):
                digest.update(block)
                copy.write(block)
        output.chmod(mode)
        manifest.append((str(relative), mode, digest.hexdigest()))
    git(CANDIDATE, "add", "--force", "--all")
    changed = git(CANDIDATE, "diff", "--cached", "--name-only", "--no-renames", "-z").decode().split("\0")[:-1]
    patch = git(CANDIDATE, "diff", "--cached", "--binary", "--no-ext-diff", "--no-textconv", "--no-renames")
    stats = git(CANDIDATE, "diff", "--cached", "--numstat", "--no-renames", "-z", "--", "tests/Orion.Tests")
    removed = [file for _, deleted, file in (row.split("\t", 2) for row in stats.decode().split("\0")[:-1]) if deleted != "0"]
    snapshot_digest = hashlib.sha256(json.dumps([sorted(manifest), sorted(prohibited)]).encode("ascii")).hexdigest()
    print(json.dumps(dict(files=changed, prohibited=prohibited, diff=patch[:PATCH_LIMIT].decode(errors="replace"),
                          diffTruncated=len(patch) > PATCH_LIMIT, removedTestLines=removed,
                          snapshotDigest=snapshot_digest)))


def process(args, env=None, cwd=CANDIDATE):
    # Drain output even after the log cap so verbose tests cannot block the pipe.
    with subprocess.Popen(args, cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as child:
        data = bytearray()
        while block := child.stdout.read(8192):
            data.extend(block[:max(0, LOG_LIMIT + 1 - len(data))])
        output = data[:LOG_LIMIT].decode(errors="replace")
        code = child.wait()
    return code, output + ("\n[Output truncated]" if len(data) > LOG_LIMIT else "")


def candidate_process(args, env=None):
    with subprocess.Popen(args, cwd=CANDIDATE, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as child:
        first = bytearray()
        tail = bytearray()
        diagnostics = []
        for raw in iter(lambda: child.stdout.readline(8192), b""):
            first.extend(raw[:max(0, 1500 - len(first))])
            tail.extend(raw)
            del tail[:-4000]
            lower = raw.lower()
            if len(diagnostics) < 20 and any(term in lower for term in (
                    b"error", b"failed", b"[fail]", b"failure", b"expected", b"actual", b"stack trace", b":line ")):
                diagnostic = raw.strip()[:600]
                if diagnostic not in diagnostics:
                    diagnostics.append(diagnostic)
        code = child.wait()
    output = b"\n".join(diagnostics) if code and diagnostics else bytes(first if code == 0 else tail)
    return code, output.decode(errors="replace")


def start_database():
    data = Path("/tmp/postgres")
    if data.exists():
        return
    for command in ([PG / "initdb", "-D", data, "-A", "trust", "--no-locale", "--encoding=UTF8"],
                    [PG / "pg_ctl", "-D", data, "-l", "/tmp/postgres.log",
                     "-o", "-h 127.0.0.1 -p 55432 -k /tmp", "-w", "start"]):
        result, output = process(command)
        if result:
            raise RuntimeError("Isolated PostgreSQL failed to start: " + output)


def verification(check, candidate_only=False):
    project = "tests/Orion.Tests/Orion.Tests.csproj"
    args = ["dotnet", "test", project, "-p:NuGetAudit=false", "--verbosity", "quiet"]
    env = os.environ.copy()
    run = candidate_process if candidate_only else process
    if check in ("baseline-tests", "candidate-tests"):
        start_database()
        env["ORION_TEST_CONNECTION"] = DB
    if check == "baseline-tests":
        changed = CANDIDATE / "tests"
        saved = Path("/tmp/candidate-tests")
        if changed.exists():
            changed.rename(saved)
        shutil.copytree(BASE / "tests", changed)
        try:
            code, output = run(args, env)
        finally:
            shutil.rmtree(changed)
            if saved.exists():
                saved.rename(changed)
    elif check == "candidate-tests":
        code, output = run(args, env)
    elif check == "backend-build":
        code, output = run(["dotnet", "build", "src/Orion/Orion.csproj", "-p:NuGetAudit=false", "--verbosity", "quiet"])
    elif check == "frontend-build":
        dependencies(CANDIDATE)
        code, output = run(["npm", "--prefix", "web", "run", "build"])
    else:
        raise ValueError("Unknown verification step")
    print(json.dumps(dict(name=check, passed=code == 0, exitCode=code, output=output)))


if __name__ == "__main__":
    action = sys.argv[1]
    if action == "prepare":
        prepare(WORK if sys.argv[2] == "agent" else CANDIDATE)
    elif action == "capture":
        capture()
    elif action == "check":
        verification(sys.argv[2])
    elif action == "candidate-check" and sys.argv[2] in ("backend-build", "frontend-build", "candidate-tests"):
        verification(sys.argv[2], candidate_only=True)
    elif action == "workspace":
        from workspace import execute
        execute(WORK, sys.argv[2])
    elif action == "functional":
        from checks import evaluate
        print(json.dumps(evaluate(sys.argv[2])))
    else:
        sys.exit("Unknown runner action")
