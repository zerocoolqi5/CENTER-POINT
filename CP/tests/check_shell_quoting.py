#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""13.9.1: device-shell quoting for `adb shell` paths.

Checks:
  1) the C# helpers Shell.Sh / Shell.WinArg / Shell.AdbShell exist with the expected logic;
  2) a Python model of those helpers round-trips hostile file names through
     Windows argv parsing (CommandLineToArgvW rules) and then POSIX sh parsing (shlex),
     which is exactly what adb does: argv joined with spaces, no escaping, run by sh;
  3) no `adb ... shell` command line in the C# sources still concatenates a path wrapped
     only in Shell.Q (double quotes are stripped by Windows before adb sees them).
"""
import re, shlex, sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
errors = []

# --- Python model of the C# helpers (must match Program.cs) ---
def sh(s):
    return "'" + s.replace("'", "'\\''") + "'"

def win_arg(s):
    out, bs = ['"'], 0
    for c in s:
        if c == '\\':
            bs += 1; continue
        if c == '"':
            out.append('\\' * (bs * 2 + 1)); out.append('"'); bs = 0; continue
        if bs:
            out.append('\\' * bs); bs = 0
        out.append(c)
    if bs:
        out.append('\\' * (bs * 2))
    out.append('"')
    return "".join(out)

def win_argv(cmdline):
    """CommandLineToArgvW / MSVCRT rules (enough for our generated command lines)."""
    args, cur, i, inq, have = [], [], 0, False, False
    n = len(cmdline)
    while i < n:
        c = cmdline[i]
        if c == '\\':
            j = i
            while j < n and cmdline[j] == '\\': j += 1
            cnt = j - i
            if j < n and cmdline[j] == '"':
                cur.append('\\' * (cnt // 2))
                if cnt % 2:
                    cur.append('"'); i = j + 1
                else:
                    i = j
                have = True
                continue
            cur.append('\\' * cnt); i = j; have = True; continue
        if c == '"':
            if inq and i + 1 < n and cmdline[i + 1] == '"':
                cur.append('"'); i += 2; continue
            inq = not inq; have = True; i += 1; continue
        if c in ' \t' and not inq:
            if have or cur: args.append("".join(cur)); cur = []; have = False
            i += 1; continue
        cur.append(c); have = True; i += 1
    if have or cur: args.append("".join(cur))
    return args

def adb_shell_args(serial, remote_cmd):
    return "-s " + serial + " shell " + win_arg(remote_cmd)

NAMES = [
    "/sdcard/Documents/CV (1).pdf",
    "/sdcard/DCIM/Ali's.jpg",
    "/sdcard/Download/a$(rm -rf x).jpg",
    "/sdcard/Download/x;reboot;.jpg",
    "/sdcard/Download/`id` & echo pwned.txt",
    "/sdcard/DCIM/صور العائلة/صورة (٢).jpg",
    "/sdcard/Download/back\\slash\\.txt",
    '/sdcard/Download/quote"inside.txt',
    "/sdcard/Download/tab\tand  two spaces.txt",
    "/sdcard/Download/'''.txt",
]

for name in NAMES:
    # stat -c '%s|%n' <path> — exactly what AdbVerifyAll builds
    remote = "stat -c '%s|%n' " + sh(name)
    argv = win_argv(adb_shell_args("SERIAL123", remote))
    if argv[:3] != ["-s", "SERIAL123", "shell"] or len(argv) != 4:
        errors.append("argv split wrong for %r: %r" % (name, argv)); continue
    device_line = " ".join(argv[3:])          # adb joins argv with spaces, no escaping
    try:
        toks = shlex.split(device_line, posix=True)
    except ValueError as e:
        errors.append("sh parse error for %r: %s" % (name, e)); continue
    if toks != ["stat", "-c", "%s|%n", name]:
        errors.append("round-trip mismatch for %r: %r" % (name, toks))

# helper text in Program.cs
prog = (ROOT / "Program.cs").read_text(encoding="utf-8")
if 'public static string Sh(string s) { return "\'" + (s ?? "").Replace("\'", "\'\\\\\'\'") + "\'"; }' not in prog:
    errors.append("Shell.Sh helper missing or changed in Program.cs")
for sym in ("public static string WinArg(string s)", "public static string AdbShell(string serial, string remoteCmd)"):
    if sym not in prog:
        errors.append("missing helper: " + sym)

# no unsafe `" shell ... " + Shell.Q(` left anywhere
bad = re.compile(r'" shell [^"]*"\s*\+\s*Shell\.Q\(')
for cs in sorted(ROOT.glob("*.cs")):
    for no, line in enumerate(cs.read_text(encoding="utf-8").splitlines(), 1):
        if bad.search(line):
            errors.append("%s:%d still passes a Shell.Q path to adb shell" % (cs.name, no))

if errors:
    print("FAIL\n" + "\n".join(errors)); sys.exit(1)
print("PASS: device-shell quoting (%d hostile names round-trip; no Shell.Q paths in adb shell)" % len(NAMES))
