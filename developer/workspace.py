"""Bounded source tools running only in the disposable agent container."""
from contextlib import contextmanager
import json
import os
import stat
import subprocess
import sys
import tempfile
from unicodedata import category

MAX_FILE = 1024 * 1024
DIR_FLAGS = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
GENERATED = {"node_modules", "bin", "obj", "dist", "TestResults"}
PRIVATE = {".git", ".ssh", ".orion", ".git-credentials", ".npmrc", ".netrc"}


def parts(path):
    if not isinstance(path, str) or not path.strip() or len(path) > 400 or "\\" in path:
        raise ValueError("Use a repository-relative path.")
    segments = path.split("/")
    if any(category(char) == "Cc" for char in path) or any(
        part in ("", ".", "..") or part in GENERATED or part.lower() in PRIVATE
        or (part.lower().startswith(".env") and part != ".env.example")
        for part in segments
    ):
        raise ValueError("Use a repository-relative source path without traversal or generated files.")
    return segments


@contextmanager
def parent(root, path):
    *folders, name = parts(path)
    directory = os.open(root, DIR_FLAGS)
    try:
        for folder in folders:
            child = os.open(folder, DIR_FLAGS, dir_fd=directory)
            os.close(directory)
            directory = child
        yield directory, name
    finally:
        os.close(directory)


def load(directory, name):
    fd = os.open(name, os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW, dir_fd=directory)
    with os.fdopen(fd, "rb") as source:
        info = os.fstat(source.fileno())
        if not stat.S_ISREG(info.st_mode) or info.st_size > MAX_FILE:
            raise ValueError("Choose a regular UTF-8 source file under 1 MiB.")
        raw = source.read(MAX_FILE + 1)
    if len(raw) > MAX_FILE or b"\0" in raw:
        raise ValueError("Choose a text file under 1 MiB.")
    return raw.decode("utf-8"), info


def replace(root, path, old, new):
    with parent(root, path) as (directory, name):
        content, info = load(directory, name)
        position = content.find(old)
        # find from the next character to catch overlapping occurrences too.
        if position < 0 or content.find(old, position + 1) >= 0:
            raise ValueError("The supplied text must match exactly once. Read the file and include more surrounding lines.")
        updated = (content[:position] + new + content[position + len(old):]).encode("utf-8")
        if len(updated) > MAX_FILE:
            raise ValueError("The resulting source file exceeds 1 MiB.")
        temporary = None
        try:
            # Scratch files stay outside the captured repository on the same tmpfs.
            with tempfile.NamedTemporaryFile(dir=root.parent, prefix=".orion-edit-", delete=False) as target:
                temporary = target.name
                target.write(updated)
                os.fchmod(target.fileno(), stat.S_IMODE(info.st_mode) & 0o777)
            current = os.stat(name, dir_fd=directory, follow_symlinks=False)
            if (current.st_ino, current.st_ctime_ns) != (info.st_ino, info.st_ctime_ns):
                raise ValueError("The file changed during the edit. Read it again.")
            os.replace(temporary, name, dst_dir_fd=directory)
        finally:
            if temporary is not None:
                try:
                    os.unlink(temporary)
                except FileNotFoundError:
                    pass
    print("Replaced one occurrence in " + path)


def git_args(root):
    return ["git", "-C", root, "--no-pager", "--literal-pathspecs", "-c", "core.fsmonitor=false"]


def files(root, pathspec, *, untracked=False, tracked=True):
    flags = (["--cached"] if tracked else []) + (["--others", "--exclude-standard"] if untracked else [])
    data = subprocess.check_output([*git_args(root), "ls-files", "-z", "--deduplicate", *flags, "--", *pathspec])
    seen = set()
    for raw in data.split(b"\0"):
        try:
            path = raw.decode("utf-8")
            parts(path)
        except (UnicodeError, ValueError):
            continue
        if path not in seen:
            seen.add(path)
            yield path


def print_files(paths):
    for index, path in enumerate(paths):
        if index == 300:
            print("[File list limited. Supply a narrower path.]")
            break
        print(path)


def search(root, pathspec, text):
    matches = scanned = 0
    for path in files(root, pathspec, untracked=True):
        try:
            with parent(root, path) as (directory, name):
                content, info = load(directory, name)
        except (UnicodeError, ValueError, OSError):
            continue
        scanned += info.st_size
        if scanned > 32 * MAX_FILE:
            print("[Search scan limited. Supply a narrower path.]")
            break
        for number, line in enumerate(content.split("\n"), 1):
            if text in line:
                start = max(0, line.index(text) - 100)
                print(f"{path}:{number}: {line[start:start + 300]}")
                matches += 1
                if matches == 60:
                    print("[Match limit reached. Supply a narrower path or search term.]")
                    return
    if not matches:
        print("No matches in the files searched.")


def run(root, action):
    if root.is_symlink() or not root.is_dir():
        raise ValueError("The repository root must be a directory in the workspace.")
    required, optional = {
        "list_files": (set(), {"path"}),
        "read_file": ({"path", "start_line", "end_line"}, set()),
        "search": ({"text"}, {"path"}),
        "replace_text": ({"path", "old_text", "new_text"}, set()),
        "git_diff": (set(), {"path"}),
    }[action]
    arguments = json.loads(sys.stdin.buffer.read(130000))
    if not isinstance(arguments, dict) or not required <= arguments.keys() <= required | optional:
        raise ValueError("Missing or unexpected arguments.")
    path = arguments.get("path")
    if "path" in arguments:
        parts(path)
    pathspec = [path] if path is not None else []
    if action == "list_files":
        print_files(files(root, pathspec))
    elif action == "read_file":
        start, end = arguments["start_line"], arguments["end_line"]
        if type(start) is not int or type(end) is not int or not 1 <= start <= end <= 1000000 or end - start >= 200:
            raise ValueError("Choose a span of at most 200 lines using positive line numbers.")
        with parent(root, path) as (directory, name):
            content, _ = load(directory, name)
        lines = content.splitlines()
        if start > len(lines):
            print(f"The file has {len(lines)} lines.")
        for number, line in enumerate(lines[start - 1:end], start):
            print(f"{number}: {line[:1000]}" + (" [Line truncated]" if len(line) > 1000 else ""))
    elif action == "search":
        text = arguments["text"]
        if not isinstance(text, str) or not 1 <= len(text) <= 300 or any(category(char) == "Cc" for char in text):
            raise ValueError("Supply one line of literal text, up to 300 characters.")
        search(root, pathspec, text)
    elif action == "replace_text":
        old, new = arguments["old_text"], arguments["new_text"]
        if (not isinstance(old, str) or not isinstance(new, str) or not 1 <= len(old) <= 10000
                or len(new) > 10000 or "\0" in old or "\0" in new):
            raise ValueError("Supply exact old and new text, up to 10,000 characters each.")
        replace(root, path, old, new)
    else:
        untracked = files(root, pathspec, untracked=True, tracked=False)
        first = next(untracked, None)
        if first is not None:
            print("Untracked files:")
            print(first)
            print_files(untracked)
        sys.stdout.flush()
        subprocess.run([*git_args(root), "diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--no-color",
                        "HEAD", "--", *pathspec], check=True)


def execute(root, action):
    try:
        run(root, action)
    except (KeyError, UnicodeError, json.JSONDecodeError):
        sys.exit("Invalid workspace tool request or file encoding.")
    except ValueError as error:
        sys.exit(str(error))
    except (OSError, subprocess.CalledProcessError):
        sys.exit("Could not access the requested regular file or run Git. Check the path and repository state.")
