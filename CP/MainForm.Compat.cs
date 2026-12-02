// -*- coding: utf-8 -*-
// Center Point — 13.10: توافق «كافة الموديلات» لنقل البيانات (أندرويد 5–15، آيفون iOS 12–18، MTP لأي جهاز)
// كل جداول الشركات/الأخطاء والمحلّلات الصِرفة هنا بمكان واحد — مختبرة بـ tests/check_compat.py
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace CenterPoint
{
    public partial class MainForm
    {
        // ======================= جدول ملاحظات الشركات (data-driven) =======================
        // المفتاح: كلمات تُطابق (بدون حساسية أحرف) ro.product.manufacturer / ro.product.brand / ro.build.display.id
        // "state:*" = حالة ADB (غير مصرّح/غير متصل) — نفس الجدول حتى تبقى كل الإرشادات بمكان واحد.
        internal static readonly (string[] keys, string hint)[] VendorQuirks = new (string[] keys, string hint)[]
        {
            (new[] { "xiaomi", "redmi", "poco", "miui", "hyperos" },
             "شاومي/ريدمي/بوكو (MIUI/HyperOS): بخيارات المطوّر فعّل «تصحيح USB (إعدادات الأمان)» — USB debugging (Security settings). بدونه النسخ للهاتف يفشل. يحتاج شريحة وحساب Mi."),
            (new[] { "huawei", "honor", "harmonyos" },
             "هواوي/هونر: افتح قفل الشاشة ووافق على «السماح بتصحيح USB» (وإذا طلب HDB وافق). إذا ما اشتغل ADB، اختار من الهاتف «نقل الملفات» وانقل بوضع 📟 MTP."),
            (new[] { "samsung" },
             "سامسونگ: افتح قفل الشاشة واضغط «سماح» على رسالة الوصول لبيانات الهاتف (Allow access / Knox). إذا ما ظهر ADB، اختار «نقل الملفات» وانقل بوضع 📟 MTP."),
            (new[] { "oppo", "realme", "oneplus", "vivo", "iqoo", "coloros", "funtouch" },
             "أوبو/ريلمي/فيفو: بخيارات المطوّر فعّل «تعطيل مراقبة الأذونات» (Disable permission monitoring)، وإلا ممكن يُرفض النسخ للهاتف."),
            (new[] { "state:unauthorized" },
             "الهاتف غير مصرّح: افتح قفل الشاشة ووافق على رسالة «السماح بتصحيح USB» (بصمة RSA) وأشّر «السماح دائماً من هذا الكمبيوتر». إذا ما ظهرت: افصل الكيبل وارجع وصّله، أو «إلغاء تراخيص تصحيح USB» من خيارات المطوّر."),
            (new[] { "state:offline" },
             "الهاتف «offline»: افصل الكيبل ورجّعه (جرّب منفذ USB ثاني أو كيبل أصلي)، وافتح القفل ووافق على رسالة التصحيح."),
        };

        // ملاحظة الشركة/الحالة (null = ماكو ملاحظة). أول تطابق بالجدول يفوز.
        internal static string VendorHint(params string[] fields)
        {
            string hay = string.Join(" ", (fields ?? new string[0]).Where(f => !string.IsNullOrWhiteSpace(f))).ToLowerInvariant();
            if (hay.Length == 0) return null;
            foreach (var q in VendorQuirks)
                foreach (var k in q.keys)
                {
                    if (k.StartsWith("state:")) { if (hay.Split(' ').Contains(k)) return q.hint; continue; }
                    if (Regex.IsMatch(hay, @"(^|[^a-z])" + Regex.Escape(k) + @"([^a-z]|$)")) return q.hint;
                }
            return null;
        }

        static string VendorHintFor(Device d)
        {
            if (d == null || d.Kind != "android") return null;
            return VendorHint(Devices.Prop(d, "ro.product.manufacturer"), Devices.Prop(d, "ro.product.brand"),
                              Devices.Prop(d, "ro.build.display.id"), Devices.Prop(d, "ro.miui.ui.version.name").Length > 0 ? "miui" : "");
        }

        // ======================= مسار التخزين بأندرويد =======================
        // الترتيب: /sdcard ثم /storage/emulated/0 ثم $EXTERNAL_STORAGE (أجهزة قديمة/مخصّصة). أمر شِل واحد يطبع أول مسار صالح.
        internal static readonly string[] StorageRootCandidates = { "/sdcard", "/storage/emulated/0", "$EXTERNAL_STORAGE" };
        internal const string StorageProbeCmd =
            "for p in /sdcard /storage/emulated/0 \"$EXTERNAL_STORAGE\"; do if [ -n \"$p\" ] && ls \"$p/\" >/dev/null 2>&1; then echo \"CPROOT=$p\"; fi; done";

        // أول CPROOT= صالح بالمخرجات حسب الترتيب أعلاه؛ "/sdcard" إذا ماكو شي
        internal static string PickStorageRoot(string probeOutput)
        {
            var found = new List<string>();
            foreach (var ln in (probeOutput ?? "").Replace("\r", "").Split('\n'))
            {
                string t = ln.Trim();
                if (!t.StartsWith("CPROOT=")) continue;
                string p = t.Substring(7).Trim().TrimEnd('/');
                if (p.StartsWith("/") && p.Length > 1 && !p.Contains("..")) found.Add(p);
            }
            foreach (var c in new[] { "/sdcard", "/storage/emulated/0" }) if (found.Contains(c)) return c;
            return found.Count > 0 ? found[0] : "/sdcard";
        }

        // تحويل مسار القسم (/sdcard/...) لجذر الجهاز الفعلي
        internal static string MapStoragePath(string catPath, string root)
        {
            if (string.IsNullOrEmpty(catPath) || string.IsNullOrEmpty(root) || root == "/sdcard") return catPath;
            if (catPath == "/sdcard") return root;
            return catPath.StartsWith("/sdcard/") ? root + catPath.Substring(7) : catPath;
        }

        // أندرويد 11+ (SDK 30+): Android/data و Android/obb ممنوعة على adb (التخزين المحصور). Android/media مسموح.
        internal static bool IsScopedBlocked(string path, int sdk)
        {
            if (sdk < 30 || string.IsNullOrEmpty(path)) return false;
            return Regex.IsMatch(path, @"/Android/(data|obb)(/|$)", RegexOptions.IgnoreCase);
        }

        static readonly Dictionary<string, string> _storageRoot = new Dictionary<string, string>();
        static string AndroidStorageRoot(Device d)
        {
            lock (_storageRoot) { string v; if (_storageRoot.TryGetValue(d.Id, out v)) return v; }
            var r = Shell.Run("adb", Shell.AdbShell(d.Id, StorageProbeCmd), 20000);
            string root = PickStorageRoot(r.outp);
            lock (_storageRoot) _storageRoot[d.Id] = root;
            return root;
        }

        static int AndroidSdk(Device d)
        {
            int sdk = 0;
            try { int.TryParse((Devices.Prop(d, "ro.build.version.sdk") ?? "").Trim(), out sdk); } catch { }
            return sdk;
        }

        // ======================= بديل «stat -c» (toolbox/busybox قديم) =======================
        // سطر «ls -l»: الحجم = الرقم اللي قبل التاريخ مباشرة. يدعم:
        //   toybox:  -rw-rw---- 1 u0_a1 media_rw 12345 2024-01-31 10:20 name
        //   toolbox: -rw-rw-r-- root sdcard_rw 12345 2015-01-31 10:20 name    (أندرويد 5 — بدون عدد الروابط)
        //   busybox: -rw-r--r--    1 root root 12345 Jan 31 10:20 name
        static readonly Regex LsLine = new Regex(
            @"^(?<type>[-dlcbps])\S*\s+.*?\s(?<size>\d+)\s+(?:\d{4}-\d{2}-\d{2}\s+\d{1,2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:\s+[+-]\d{4})?|[A-Z][a-z]{2}\s+\d{1,2}\s+(?:\d{1,2}:\d{2}|\d{4}))\s(?<name>.*)$",
            RegexOptions.Compiled);

        // (نوع، حجم، اسم) أو null
        internal static (char type, long size, string name)? ParseLsLine(string line)
        {
            var m = LsLine.Match((line ?? "").TrimEnd('\r'));
            if (!m.Success) return null;
            long sz; if (!long.TryParse(m.Groups["size"].Value, out sz)) return null;
            string name = m.Groups["name"].Value;
            if (m.Groups["type"].Value == "l") { int arrow = name.IndexOf(" -> "); if (arrow > 0) name = name.Substring(0, arrow); }
            return (m.Groups["type"].Value[0], sz, name);
        }

        // مخرجات «echo CPF_<i>; ls -l '<path>'» → رقم الملف ← الحجم (الملفات العادية فقط)
        internal static Dictionary<int, long> ParseIndexedLs(string output)
        {
            var res = new Dictionary<int, long>();
            int cur = -1;
            foreach (var raw in (output ?? "").Replace("\r", "").Split('\n'))
            {
                var mk = Regex.Match(raw.Trim(), @"^CPF_(\d+)$");
                if (mk.Success) { cur = int.Parse(mk.Groups[1].Value); continue; }
                if (cur < 0 || res.ContainsKey(cur)) continue;
                var p = ParseLsLine(raw);
                if (p != null && p.Value.type == '-') res[cur] = p.Value.size;
            }
            return res;
        }

        // مخرجات «ls -lR '<dir>'» → المسار الكامل ← الحجم (الملفات العادية فقط)
        internal static Dictionary<string, long> ParseLsRecursive(string output, string baseDir)
        {
            var res = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            string dir = (baseDir ?? "").TrimEnd('/');
            foreach (var raw in (output ?? "").Replace("\r", "").Split('\n'))
            {
                string ln = raw.TrimEnd();
                if (ln.Length == 0 || ln.StartsWith("total ")) continue;
                if (ln.EndsWith(":") && ln.StartsWith("/")) { dir = ln.Substring(0, ln.Length - 1).TrimEnd('/'); continue; }
                var p = ParseLsLine(ln);
                if (p != null && p.Value.type == '-' && p.Value.name.Length > 0) res[dir + "/" + p.Value.name] = p.Value.size;
            }
            return res;
        }

        // هل الجهاز يدعم «stat -c»؟ (مخزّن لكل جهاز)
        static readonly Dictionary<string, bool> _hasStat = new Dictionary<string, bool>();
        static bool AdbHasStatC(Device d)
        {
            lock (_hasStat) { bool v; if (_hasStat.TryGetValue(d.Id, out v)) return v; }
            var r = Shell.Run("adb", Shell.AdbShell(d.Id, "stat -c %s /system/build.prop"), 15000);
            long n; bool ok = r.ok && long.TryParse((r.outp ?? "").Trim(), out n);
            lock (_hasStat) _hasStat[d.Id] = ok;
            return ok;
        }

        // أحجام ملفات عبر «ls -l» (بديل stat) — مسار ← حجم؛ الملف المفقود ما يظهر
        static Dictionary<string, long> AdbSizesViaLs(Device d, IList<string> remotes)
        {
            var got = new Dictionary<string, long>();
            for (int i = 0; i < remotes.Count; i += 50)
            {
                int n = Math.Min(50, remotes.Count - i);
                var parts = new List<string>();
                for (int k = 0; k < n; k++) parts.Add("echo CPF_" + k + "; ls -l " + Shell.Sh(remotes[i + k]) + " 2>/dev/null");
                var r = Shell.Run("adb", Shell.AdbShell(d.Id, string.Join("; ", parts)), 120000);
                foreach (var kv in ParseIndexedLs(r.outp)) got[remotes[i + kv.Key]] = kv.Value;
            }
            return got;
        }

        // ======================= آيفون: رسائل الأخطاء الشائعة =======================
        internal static readonly (string[] keys, string hint)[] IosErrorHints = new (string[] keys, string hint)[]
        {
            (new[] { "تعذّر تشغيل pymobiledevice3", "is not recognized", "No such file or directory: 'pymobiledevice3'", "The system cannot find the file" },
             "أداة الآيفون (pymobiledevice3) غير مثبّتة: ثبّت Python ثم «pip install pymobiledevice3» وأعد تشغيل البرنامج."),
            (new[] { "PairingDialogResponsePending", "NotPairedError", "PasswordProtected", "InvalidHostID", "PairingError", "UserDeniedPairing", "pair record" },
             "افتح قفل الآيفون واضغط «وثوق» (Trust) واكتب رمز القفل، وبعدين اضغط «تحديث الأجهزة» وأعد المحاولة."),
            (new[] { "ConnectionFailedToUsbmuxdError", "usbmuxd", "MuxException", "NoDeviceConnectedError", "DeviceNotFoundError", "ConnectionFailedError" },
             "الكمبيوتر ما يشوف الآيفون: ثبّت «Apple Devices» أو iTunes من مايكروسوفت ستور (تعريفات آبل)، وجرّب كيبل أصلي ومنفذ USB ثاني."),
        };

        internal static string IosHint(string output)
        {
            if (string.IsNullOrEmpty(output)) return null;
            foreach (var q in IosErrorHints)
                foreach (var k in q.keys)
                    if (output.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return q.hint;
            return null;
        }

        // «ProductVersion: 17.5.1» أو JSON "ProductVersion": "17.5.1" → "17.5.1"
        internal static string ParseIosValue(string output, string key)
        {
            var m = Regex.Match(output ?? "", "\"?" + Regex.Escape(key) + "\"?\\s*[:=]\\s*\"?([^\",\\r\\n]+)\"?");
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }

        // معلومات الآيفون (إصدار iOS + رمز الموديل) عبر lockdown — خدمة عادية، مو خدمات مطوّر (تشتغل iOS 12–18 بدون نفق)
        static readonly Dictionary<string, (bool ok, string ver, string type, string hint)> _iosInfo = new Dictionary<string, (bool, string, string, string)>();
        static (bool ok, string ver, string type, string hint) IosInfo(Device d, bool refresh = false)
        {
            lock (_iosInfo) { (bool, string, string, string) v; if (!refresh && _iosInfo.TryGetValue(d.Id, out v)) return v; }
            var r = Shell.Run("pymobiledevice3", "lockdown info --udid " + d.Id, 30000);
            string ver = ParseIosValue(r.outp, "ProductVersion"), type = ParseIosValue(r.outp, "ProductType");
            bool ok = r.ok && ver.Length > 0;
            var res = (ok, ver, type, ok ? null : (IosHint(r.outp) ?? "تعذّر الاتصال بالآيفون: افتح القفل واضغط «وثوق»، وتأكد من تعريفات آبل."));
            if (res.Item1) lock (_iosInfo) _iosInfo[d.Id] = res;
            return res;
        }

        // سطر عربي يوصف الجهاز: الموديل + إصدار النظام + طريقة النقل
        string DeviceInfoLine(Device d)
        {
            if (d == null) return "";
            if (d.Kind == "android")
            {
                string rel = Devices.Prop(d, "ro.build.version.release"); int sdk = AndroidSdk(d);
                return d.Model + " — أندرويد " + (rel.Length > 0 ? rel : "؟") + (sdk > 0 ? " (SDK " + sdk + ")" : "") + " — الطريقة: ADB (نقل كامل)";
            }
            if (d.Kind == "mtp") return d.Model + " — أندرويد (الإصدار ما يبين عبر MTP) — الطريقة: MTP (وسائط وملفات)";
            var ii = IosInfo(d);
            return "آيفون " + (ii.type.Length > 0 ? ii.type + " " : "") + "— iOS " + (ii.ver.Length > 0 ? ii.ver : "؟") + " — الطريقة: Apple AFC (وسائط فقط)";
        }
    }
}
