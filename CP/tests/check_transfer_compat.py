#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""13.10: pure-logic checks for the transfer follow-ups and the all-models compatibility pass.

Python models of the C# helpers, plus checks that the C# source still contains the
expressions the models mirror (same approach as check_shell_quoting.py). Covers:
  - ls -l size parser (stat -c fallback) on toybox / toolbox (Android 5) / busybox output
  - storage-root resolution order and path mapping, scoped-storage skip (Android 11+)
  - vendor-quirk table lookup (read from MainForm.Compat.cs) and iOS error hints
  - same-name renaming, byte-based progress/ETA, size-based timeout
  - file:// URI encoding for the media-scan broadcast
  - iPhone restore --source pick, contacts query quoting round-trip
  - web UI selects devices by id; contacts default OFF
"""
import re, shlex, sys, math
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
errors = []
def check(cond, msg):
    if not cond: errors.append(msg)

compat = (ROOT / "MainForm.Compat.cs").read_text(encoding="utf-8")
engine = (ROOT / "MainForm.Engine.cs").read_text(encoding="utf-8")
prog = (ROOT / "Program.cs").read_text(encoding="utf-8")
ui = (ROOT / "ui" / "index.html").read_text(encoding="utf-8")

# ---------------- ls -l parser (regex taken from the C# source) ----------------
m = re.search(r'static readonly Regex LsLine = new Regex\(\s*@"((?:[^"]|"")*)"', compat)
check(m is not None, "LsLine regex not found in MainForm.Compat.cs")
LS = re.compile(m.group(1).replace('""', '"').replace("(?<", "(?P<")) if m else None

def parse_ls_line(line):
    mm = LS.match(line.rstrip("\r"))
    if not mm: return None
    name = mm.group("name")
    if mm.group("type") == "l" and " -> " in name: name = name[:name.index(" -> ")]
    return (mm.group("type"), int(mm.group("size")), name)

LS_CASES = [
    ("-rw-rw---- 1 u0_a123 media_rw 4194304 2024-01-31 10:20 /sdcard/DCIM/IMG 1.jpg", ("-", 4194304, "/sdcard/DCIM/IMG 1.jpg")),  # toybox
    ("-rw-rw-r-- root     sdcard_rw   12345 2015-01-31 10:20 photo.jpg", ("-", 12345, "photo.jpg")),                         # toolbox (Android 5)
    ("-rw-r--r--    1 root     root        777 Jan 31 10:20 a.txt", ("-", 777, "a.txt")),                                       # busybox
    ("-rw-r--r--    1 root     root    8589934592 Mar  3  2023 big video.mp4", ("-", 8589934592, "big video.mp4")),            # busybox old year, >4GB
    ("-rw-rw---- 1 u0_a1 media_rw 99 2024-02-01 09:05:33.123456789 +0300 صورة (٢).jpg", ("-", 99, "صورة (٢).jpg")),            # toybox --full-time style
    ("drwxrwx--x 3 root sdcard_rw 3488 2024-01-31 10:20 Camera", ("d", 3488, "Camera")),
    ("lrwxrwxrwx 1 root root 21 2024-01-31 10:20 sdcard -> /storage/self/primary", ("l", 21, "sdcard")),
]
if LS:
    for line, want in LS_CASES:
        got = parse_ls_line(line)
        check(got == want, "ls parse %r -> %r (want %r)" % (line, got, want))
    check(parse_ls_line("total 24") is None, "ls parse should ignore 'total'")
    check(parse_ls_line("ls: /x: No such file or directory") is None, "ls parse should ignore errors")

def parse_indexed_ls(out):
    res, cur = {}, -1
    for raw in out.replace("\r", "").split("\n"):
        mk = re.match(r"^CPF_(\d+)$", raw.strip())
        if mk: cur = int(mk.group(1)); continue
        if cur < 0 or cur in res: continue
        p = parse_ls_line(raw)
        if p and p[0] == "-": res[cur] = p[1]
    return res

if LS:
    out = "CPF_0\n-rw-rw---- 1 a b 10 2024-01-01 10:00 /sdcard/a.jpg\nCPF_1\nCPF_2\n-rw-rw-r-- root sdcard_rw 30 2015-01-01 10:00 c d.jpg\n"
    check(parse_indexed_ls(out) == {0: 10, 2: 30}, "indexed ls parse wrong: %r" % parse_indexed_ls(out))
check('"echo CPF_" + k + "; ls -l " + Shell.Sh(remotes[i + k])' in compat, "AdbSizesViaLs must quote each path with Shell.Sh")

def parse_ls_recursive(out, base):
    res, d = {}, base.rstrip("/")
    for raw in out.replace("\r", "").split("\n"):
        ln = raw.rstrip()
        if not ln or ln.startswith("total "): continue
        if ln.endswith(":") and ln.startswith("/"): d = ln[:-1].rstrip("/"); continue
        p = parse_ls_line(ln)
        if p and p[0] == "-" and p[2]: res[(d + "/" + p[2]).lower()] = p[1]
    return res

if LS:
    out = ("/sdcard/DCIM:\ntotal 8\ndrwxrwx--x 2 root sdcard_rw 3488 2024-01-31 10:20 Camera\n"
           "-rw-rw---- 1 u0 media_rw 5 2024-01-31 10:20 x.jpg\n\n/sdcard/DCIM/Camera:\n"
           "-rw-rw---- 1 u0 media_rw 7 2024-01-31 10:20 IMG 2.jpg\n")
    want = {"/sdcard/dcim/x.jpg": 5, "/sdcard/dcim/camera/img 2.jpg": 7}
    check(parse_ls_recursive(out, "/sdcard/DCIM") == want, "ls -lR parse wrong: %r" % parse_ls_recursive(out, "/sdcard/DCIM"))

# ---------------- storage root resolution ----------------
check('{ "/sdcard", "/storage/emulated/0", "$EXTERNAL_STORAGE" }' in compat, "storage root candidate order changed")
check("for p in /sdcard /storage/emulated/0 \\\"$EXTERNAL_STORAGE\\\"" in compat, "storage probe command order changed")

def pick_storage_root(out):
    found = []
    for ln in out.replace("\r", "").split("\n"):
        t = ln.strip()
        if not t.startswith("CPROOT="): continue
        p = t[7:].strip().rstrip("/")
        if p.startswith("/") and len(p) > 1 and ".." not in p: found.append(p)
    for c in ("/sdcard", "/storage/emulated/0"):
        if c in found: return c
    return found[0] if found else "/sdcard"

check(pick_storage_root("CPROOT=/sdcard\nCPROOT=/storage/emulated/0\n") == "/sdcard", "root: /sdcard first")
check(pick_storage_root("CPROOT=/storage/emulated/0\nCPROOT=/storage/emulated/0\n") == "/storage/emulated/0", "root: emulated/0 when no /sdcard")
check(pick_storage_root("CPROOT=/mnt/sdcard/\n") == "/mnt/sdcard", "root: $EXTERNAL_STORAGE fallback")
check(pick_storage_root("") == "/sdcard", "root: default /sdcard")
check(pick_storage_root("CPROOT=/../x\n") == "/sdcard", "root: reject ..")

def map_path(cat, root):
    if not cat or not root or root == "/sdcard": return cat
    if cat == "/sdcard": return root
    return root + cat[7:] if cat.startswith("/sdcard/") else cat
check(map_path("/sdcard/DCIM", "/storage/emulated/0") == "/storage/emulated/0/DCIM", "map path")
check(map_path("/sdcard/DCIM", "/sdcard") == "/sdcard/DCIM", "map path identity")
check(map_path("/sdcardX/a", "/mnt/sdcard") == "/sdcardX/a", "map path must not touch /sdcardX")

def scoped_blocked(path, sdk):
    return sdk >= 30 and bool(re.search(r"/Android/(data|obb)(/|$)", path, re.I))
check(scoped_blocked("/sdcard/Android/data/com.whatsapp", 30), "scoped: Android/data blocked on 11")
check(not scoped_blocked("/sdcard/Android/data/com.whatsapp", 29), "scoped: allowed on 10")
check(not scoped_blocked("/sdcard/Android/media/com.whatsapp/WhatsApp", 34), "scoped: Android/media allowed")
check('@"/Android/(data|obb)(/|$)"' in compat and "sdk < 30" in compat, "IsScopedBlocked rule changed")

# ---------------- vendor quirk table ----------------
table = re.findall(r'\(new\[\] \{ ([^}]*) \},\s*\n\s*"([^"]+)"\)', compat)
quirks = [([k.strip().strip('"') for k in keys.split(",")], hint) for keys, hint in table]
check(len(quirks) >= 6 + 3, "expected vendor + iOS tables, got %d rows" % len(quirks))
vendor = [q for q in quirks if not any(k.startswith(("تعذّر", "is not", "No such", "The system", "Pairing", "NotPaired", "Connection", "usbmuxd", "Mux", "NoDevice", "DeviceNotFound", "Password", "Invalid", "UserDenied", "pair record")) for k in q[0])]

def vendor_hint(*fields):
    hay = " ".join(f for f in fields if f and f.strip()).lower()
    if not hay: return None
    for keys, hint in vendor:
        for k in keys:
            if k.startswith("state:"):
                if k in hay.split(" "): return hint
                continue
            if re.search(r"(^|[^a-z])" + re.escape(k) + r"([^a-z]|$)", hay): return hint
    return None

h = vendor_hint("Xiaomi", "Redmi", "")
check(h and "إعدادات الأمان" in h, "Xiaomi hint")
check("HDB" in (vendor_hint("HUAWEI", "HONOR", "") or ""), "Huawei hint")
check("MTP" in (vendor_hint("samsung", "samsung", "UP1A.231005.007") or ""), "Samsung hint")
check("مراقبة الأذونات" in (vendor_hint("realme", "realme", "") or ""), "Realme hint")
check("مراقبة الأذونات" in (vendor_hint("vivo", "", "") or ""), "Vivo hint")
check("RSA" in (vendor_hint("state:unauthorized") or ""), "unauthorized hint")
check("offline" in (vendor_hint("state:offline") or ""), "offline hint")
check(vendor_hint("Google", "google", "AP1A") is None, "Pixel has no hint")
check(vendor_hint("samsungx") is None, "whole-word match only")
check(vendor_hint("") is None, "empty")
check('k.StartsWith("state:")' in compat and '@"(^|[^a-z])" + Regex.Escape(k) + @"([^a-z]|$)"' in compat, "VendorHint matching rule changed")

ios_rows = [q for q in quirks if q not in vendor]
def ios_hint(out):
    if not out: return None
    for keys, hint in ios_rows:
        for k in keys:
            if k.lower() in out.lower(): return hint
    return None
check("وثوق" in (ios_hint("pymobiledevice3.exceptions.PairingDialogResponsePending") or ""), "iOS trust hint")
check("Apple Devices" in (ios_hint("ConnectionFailedToUsbmuxdError") or ""), "iOS driver hint")
check("pip install" in (ios_hint("تعذّر تشغيل pymobiledevice3: The system cannot find the file specified") or ""), "pymobiledevice3 missing hint")
check(ios_hint("all good") is None, "iOS no hint")
for dev_only in ("developer", "dvt ", "remote start-tunnel", "lockdown start-tunnel"):
    check(("\"" + dev_only) not in engine and ("\"" + dev_only) not in compat, "developer-only service used: " + dev_only)

def parse_ios_value(out, key):
    mm = re.search('"?' + re.escape(key) + '"?\\s*[:=]\\s*"?([^",\\r\\n]+)"?', out or "")
    return mm.group(1).strip() if mm else ""
check(parse_ios_value('{\n "ProductType": "iPhone15,2",\n "ProductVersion": "17.5.1",\n}', "ProductVersion") == "17.5.1", "iOS version JSON")
check(parse_ios_value("ProductVersion: 12.5.7\n", "ProductVersion") == "12.5.7", "iOS version text")

# ---------------- same-name renaming ----------------
def unique_name(name, taken):
    dot = name.rfind(".")
    stem, ext = (name[:dot], name[dot:]) if dot > 0 else (name, "")
    for n in range(1, 10000):
        c = "%s (%d)%s" % (stem, n, ext)
        if not taken(c): return c
check(unique_name("IMG_0001.HEIC", lambda c: False) == "IMG_0001 (1).HEIC", "unique 1")
check(unique_name("IMG_0001.HEIC", lambda c: c in {"IMG_0001 (1).HEIC"}) == "IMG_0001 (2).HEIC", "unique 2")
check(unique_name("README", lambda c: False) == "README (1)", "unique no ext")
check('string c = stem + " (" + n + ")" + ext; if (!taken(c)) return c;' in engine, "UniqueName changed")
check("IosResolveNames(existing, r.dp, r.local, files, notes, nameFail)" in engine, "iOS target must use the same-name policy")
check('"afc rm " + Shell.Q(destRemote)' in engine, "iOS partial-file cleanup missing")

# ---------------- progress / ETA by bytes ----------------
def progress_pct(tb, db, tf, df):
    if tb > 0: p = min(max(db, 0), tb) / tb * 100.0
    elif tf > 0: p = min(max(df, 0), tf) / tf * 100.0
    else: return 0
    v = math.floor(p)
    if v >= 100 and (df < tf or (tb > 0 and db < tb)): v = 99
    return max(0, min(100, v))
check(progress_pct(1000, 500, 2, 1) == 50, "pct bytes")
check(progress_pct(4 * 2**30, 4 * 2**30 - 1, 2, 1) == 99, "pct capped below 100 while files remain")
check(progress_pct(0, 0, 4, 1) == 25, "pct by files when size unknown")
check(progress_pct(100, 100, 3, 3) == 100, "pct done")

def eta(tb, db, secs, tf, df):
    if secs < 2: return 0
    if tb > 0:
        if db <= 0: return 0
        return int(min(max(0, tb - db) / (db / secs), 864000))
    if df <= 0: return 0
    return int(min(max(0, tf - df) / (df / secs), 864000))
check(eta(1000, 250, 10, 0, 0) == 30, "eta bytes")
check(eta(1000, 0, 10, 0, 0) == 0, "eta unknown")
check("int etaSec = EtaSeconds(xTotalBytes, xDoneBytes, secs, xTotal, xDone);" in prog, "PostXfer must use byte ETA")
check("int pct = ProgressPct(xTotalBytes, xDoneBytes, xTotal, xDone);" in prog, "PostXfer must use byte pct")

# ---------------- timeout formula (13.9.1, unchanged) ----------------
def file_timeout_ms(b):
    return min(120000 + max(0, b) // (8 * 1024 * 1024) * 1000, 7200000)
check(file_timeout_ms(0) == 120000 and file_timeout_ms(8 * 2**30) == 120000 + 1024 * 1000, "timeout formula")
check(file_timeout_ms(10**13) == 7200000, "timeout cap")
check("long ms = 120000L + Math.Max(0L, bytes) / (8L * 1024 * 1024) * 1000L;" in engine, "FileTimeoutMs changed")

# ---------------- media scan URI ----------------
def file_uri(path):
    out = ["file://"]
    for b in path.encode("utf-8"):
        c = chr(b)
        out.append(c if (c.isascii() and (c.isalnum() or c in "-_.~/")) else "%%%02X" % b)
    return "".join(out)
from urllib.parse import unquote, urlparse
for p in ["/sdcard/DCIM/Camera/IMG 1.jpg", "/sdcard/DCIM/a#b?c%d.jpg", "/sdcard/DCIM/صورة.jpg", "/sdcard/x'y.jpg"]:
    u = file_uri(p)
    check(re.fullmatch(r"file://[A-Za-z0-9\-_.~/%]+", u) is not None, "uri has unsafe char: " + u)
    check(unquote(urlparse(u).path) == p, "uri round-trip " + p)
check("MEDIA_SCANNER_SCAN_FILE -d \" + Shell.Sh(AndroidFileUri(p))" in engine, "media scan must quote the URI")
check("content call --uri content://media --method scan_volume --arg external_primary" in engine, "media scan fallback missing")

# ---------------- iPhone restore --source ----------------
def pick_source(found, target):
    if not found: return None
    others = [f for f in found if f[0].lower() != target.lower()]
    pool = others or found
    return sorted(pool, key=lambda x: (-x[1], x[0].lower()))[0][0]
check(pick_source([("AAA", 1), ("TGT", 5)], "TGT") == "AAA", "restore picks the other phone")
check(pick_source([("TGT", 5)], "tgt") == "TGT", "restore own backup")
check(pick_source([("A", 1), ("B", 3)], "T") == "B", "restore newest")
check(pick_source([], "T") is None, "restore none")
check('(otherPhone ? " --source " + srcUdid : "")' in prog, "IosRestore must pass --source")

# ---------------- contacts query quoting (M9) ----------------
def sh(s): return "'" + s.replace("'", "'\\''") + "'"
cmd = "content query --uri content://com.android.contacts/data --where " + sh("mimetype='vnd.android.cursor.item/phone_v2'") + " --projection display_name:data1"
check(shlex.split(cmd)[5] == "mimetype='vnd.android.cursor.item/phone_v2'", "contacts where clause round-trip")
check('Shell.Sh("mimetype=\'vnd.android.cursor.item/phone_v2\'")' in engine, "contacts query must use Shell.Sh")
check("Shell.AdbShell(s.Id, ContactsQueryCmd())" in engine, "contacts query must go through Shell.AdbShell")

# ---------------- MTP stable id / web UI by id ----------------
check('Id = "mtp:" + path' in prog, "MTP id must be the shell path (PnP), not the display name")
check("MtpDeviceItemByName" not in engine, "old MTP lookup by name still used")
check("post({cmd:'startTransfer', srcId:s, dstId:t, cats:cats});" in ui, "web UI must send device ids")
check(re.search(r"\{id:'contacts'[^}]*on:false", ui) is not None, "contacts must default to OFF")
check("devices.FindIndex(x => x.Id == srcId)" in prog, "StartTransferWeb must resolve by Id")

if errors:
    print("FAIL\n" + "\n".join(errors)); sys.exit(1)
print("PASS: transfer 13.10 logic + compatibility (%d ls samples, %d vendor rows, %d iOS rows)" % (len(LS_CASES), len(vendor), len(ios_rows)))
