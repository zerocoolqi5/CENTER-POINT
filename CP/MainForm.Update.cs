// -*- coding: utf-8 -*-
// Center Point - فحص التحديثات التلقائي عبر GitHub Releases — partial class
using System;
using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CenterPoint
{
    public partial class MainForm
    {
        // عدّلها لو اسم المستودع مختلف
        const string GhOwner = "zerocoolqi5";
        const string GhRepo = "center-point";

        static string CurrentVersion()
        {
            try
            {
                var v = Assembly.GetExecutingAssembly().GetName().Version;
                return v != null ? v.Major + "." + v.Minor + "." + v.Build : "0.0.0";
            }
            catch { return "0.0.0"; }
        }

        // ===== الإعدادات المحلية (تبقى على كل جهاز): التحديث التلقائي + مجلد البيانات المشترك =====
        bool _settingsLoaded = false, _autoUpdate = true;
        string _dataDir = "";
        string _storeUrl = ""; // رابط المتجر البديل (يدوي، اختياري) — فارغ = الافتراضي
        // app_settings.json محلي دائماً (يحمل إعداد مجلد البيانات نفسه) — لا يُنقل للمجلد المشترك
        string AutoUpdatePath { get => System.IO.Path.Combine(LocalExportsDir, "app_settings.json"); }

        bool AutoUpdateEnabled
        {
            get { if (!_settingsLoaded) LoadSettings(); return _autoUpdate; }
            set { _autoUpdate = value; _settingsLoaded = true; SaveSettings(); }
        }

        // مجلد البيانات المشترك (OneDrive/شبكة). فارغ = الافتراضي المحلي.
        string DataFolder
        {
            get { if (!_settingsLoaded) LoadSettings(); return _dataDir; }
            set { _dataDir = value ?? ""; _settingsLoaded = true; SaveSettings(); }
        }

        // "storeUrl" بملف app_settings.json — يتحقق منه MainForm.Store.cs (ValidStoreBase)
        string StoreUrlSetting
        {
            get { if (!_settingsLoaded) LoadSettings(); return _storeUrl; }
        }

        void LoadSettings()
        {
            _settingsLoaded = true;
            try
            {
                if (System.IO.File.Exists(AutoUpdatePath))
                    using (var doc = JsonDocument.Parse(System.IO.File.ReadAllText(AutoUpdatePath)))
                    {
                        if (doc.RootElement.TryGetProperty("autoUpdate", out var v)) _autoUpdate = v.GetBoolean();
                        if (doc.RootElement.TryGetProperty("dataDir", out var dd)) _dataDir = dd.GetString() ?? "";
                        if ((doc.RootElement.TryGetProperty("storeUrl", out var su) || doc.RootElement.TryGetProperty("StoreUrl", out su))
                            && su.ValueKind == JsonValueKind.String) _storeUrl = su.GetString() ?? "";
                    }
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                string json = "{\"autoUpdate\":" + (_autoUpdate ? "true" : "false") +
                              ",\"dataDir\":" + System.Text.Json.JsonSerializer.Serialize(_dataDir ?? "") +
                              (string.IsNullOrEmpty(_storeUrl) ? "" : ",\"storeUrl\":" + System.Text.Json.JsonSerializer.Serialize(_storeUrl)) + "}";
                System.IO.File.WriteAllText(AutoUpdatePath, json, new System.Text.UTF8Encoding(false));
            }
            catch { }
        }

        // فحص عند بدء التشغيل (صامت) — مُفعّل افتراضياً، ويؤجَّل أثناء أي عملية جارية
        async void CheckUpdateStartup()
        {
            if (!AutoUpdateEnabled) return;
            try { await Task.Delay(3000); } catch { }
            // تأجيل الفحص إذا فيه عملية نقل/صيانة جارية — لا نقاطعها
            int waited = 0;
            while (opBusy && waited < 1800) { try { await Task.Delay(5000); } catch { } waited += 5; }
            if (opBusy) return; // عملية طويلة — لا نزعج؛ يبقى الفحص اليدوي متاحاً
            CheckUpdate(true);
        }

        // silent=true: يعرض فقط عند توفّر تحديث. false: يعرض النتيجة دائماً (زر الإعدادات).
        async void CheckUpdate(bool silent)
        {
            // لا نبدأ فحص/تثبيت تحديث أثناء عملية نقل أو صيانة جارية
            if (opBusy)
            {
                if (!silent)
                    MessageBox.Show("هناك عملية جارية (نقل/صيانة). سيتم فحص التحديثات بعد انتهائها حفاظاً على العملية.",
                        "التحديثات", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string cur = CurrentVersion();
            try
            {
                using (var http = new HttpClient())
                {
                    http.Timeout = TimeSpan.FromSeconds(15);
                    http.DefaultRequestHeaders.Add("User-Agent", "CenterPoint-Updater");
                    http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
                    string api = "https://api.github.com/repos/" + GhOwner + "/" + GhRepo + "/releases/latest";

                    var resp = await http.GetAsync(api);
                    if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        // 404 = المستودع غير موجود بعد أو بلا إصدار منشور — ليست مشكلة إنترنت
                        CpLog("INFO", "لا توجد إصدارات منشورة بعد (" + GhOwner + "/" + GhRepo + ")");
                        if (!silent)
                            MessageBox.Show("لا توجد إصدارات منشورة بعد.\r\nبعد رفع المشروع على GitHub ونشر إصدار (tag) سيعمل الفحص تلقائياً.",
                                "التحديثات", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    resp.EnsureSuccessStatusCode();
                    string json = await resp.Content.ReadAsStringAsync();

                    string tag = "", htmlUrl = "", exeUrl = "", sha256Url = "";
                    using (var doc = JsonDocument.Parse(json))
                    {
                        var root = doc.RootElement;
                        if (root.TryGetProperty("tag_name", out var t)) tag = t.GetString() ?? "";
                        if (root.TryGetProperty("html_url", out var h)) htmlUrl = h.GetString() ?? "";
                        // نختار ملف التحديث المناسب لهذا الجهاز بالاسم الكامل (32 بت أو 64 بت) ويا بصمته
                        string wantExe = UpdateExeAssetName().ToLowerInvariant();
                        string wantSha = UpdateShaAssetName().ToLowerInvariant();
                        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                            foreach (var a in assets.EnumerateArray())
                            {
                                string nm = a.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                                string low = nm.ToLowerInvariant();
                                if (low == wantExe && a.TryGetProperty("browser_download_url", out var du))
                                    exeUrl = du.GetString() ?? "";
                                else if (low == wantSha && a.TryGetProperty("browser_download_url", out var ds))
                                    sha256Url = ds.GetString() ?? "";
                            }
                        if (exeUrl != "" && sha256Url == "")
                        {
                            // بدون بصمة ما نثبّت تلقائياً — نفتح صفحة التحميل اليدوي بدلها
                            CpLog("WARN", "الإصدار " + tag + " ما بيه بصمة للملف " + wantExe + " — التحديث التلقائي متوقف لهذا الإصدار.");
                            exeUrl = "";
                        }
                    }
                    string latest = (tag ?? "").TrimStart('v', 'V').Trim();
                    if (string.IsNullOrWhiteSpace(latest))
                    {
                        if (!silent) MessageBox.Show("لم يُعثر على إصدارات منشورة بعد.", "التحديثات", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }

                    if (IsNewer(latest, cur))
                    {
                        CpLog("INFO", "تحديث متوفّر: " + latest + " (الحالي " + cur + ")");
                        if (exeUrl != "")
                        {
                            var ch = MessageBox.Show("يتوفّر إصدار جديد: " + latest + "\r\nالإصدار الحالي: " + cur +
                                "\r\n\r\nنعم = تحديث تلقائي كامل (يُغلق البرنامج، يُحدّث، ويُعاد فتحه)\r\nلا = فتح صفحة التحميل يدوياً",
                                "تحديث متوفّر", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
                            if (ch == DialogResult.Yes)
                            {
                                // 13.9.1: ممكن بدأت عملية نقل وهذي الرسالة مفتوحة — ما نثبّت وسط عملية
                                if (opBusy) { MessageBox.Show("بدأت عملية (" + opName + ") — سيُطلب التحديث بعد انتهائها. استخدم «فحص التحديثات» من الإعدادات لاحقاً.", "التحديثات", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                                await DownloadAndInstall(exeUrl, latest, htmlUrl, sha256Url); return;
                            }
                            if (ch == DialogResult.No) OpenUrl(htmlUrl != "" ? htmlUrl : "https://github.com/" + GhOwner + "/" + GhRepo + "/releases/latest");
                        }
                        else
                        {
                            // لا يوجد مرفق exe — افتح الصفحة
                            if (MessageBox.Show("يتوفّر إصدار جديد: " + latest + "\r\nالإصدار الحالي: " + cur + "\r\n\r\nفتح صفحة التحميل الآن؟ (لا يوجد ملف تثبيت مباشر في الإصدار)",
                                "تحديث متوفّر", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                                OpenUrl(htmlUrl != "" ? htmlUrl : "https://github.com/" + GhOwner + "/" + GhRepo + "/releases/latest");
                        }
                    }
                    else if (!silent)
                    {
                        MessageBox.Show("أنت على أحدث إصدار ✔  (" + cur + ")", "التحديثات", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                }
            }
            catch (Exception ex)
            {
                CpLog("WARN", "فحص التحديثات: " + ex.Message);
                if (!silent)
                    MessageBox.Show("تعذّر فحص التحديثات.\r\nتأكد من الإنترنت ومن وجود المستودع:\r\n" + GhOwner + "/" + GhRepo + "\r\n\r\n" + ex.Message,
                        "التحديثات", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // أسماء ملفات التحديث بالإصدار (لازم تطابق build.yml):
        //   64 بت: CenterPoint-Transfer.exe + CenterPoint-Transfer.exe.sha256
        //   32 بت: CenterPoint-Transfer-x86.exe.update + CenterPoint-Transfer-x86.exe.update.hash
        // ملفات 32 بت أسماؤها ما تنتهي بـ .exe/.sha256 حتى النسخ القديمة (13.8 وقبل) ما تختارها بالغلط.
        static bool IsX86Build() { return RuntimeInformation.ProcessArchitecture == Architecture.X86; }
        static string UpdateExeAssetName() { return IsX86Build() ? "CenterPoint-Transfer-x86.exe.update" : "CenterPoint-Transfer.exe"; }
        static string UpdateShaAssetName() { return IsX86Build() ? "CenterPoint-Transfer-x86.exe.update.hash" : "CenterPoint-Transfer.exe.sha256"; }

        // مقارنة إصدارين "a.b.c" — صحيح لو latest أحدث من cur
        static bool IsNewer(string latest, string cur)
        {
            int[] a = VerParts(latest), b = VerParts(cur);
            int n = Math.Max(a.Length, b.Length);
            for (int i = 0; i < n; i++)
            {
                int x = i < a.Length ? a[i] : 0;
                int y = i < b.Length ? b[i] : 0;
                if (x != y) return x > y;
            }
            return false;
        }

        static int[] VerParts(string v)
        {
            var parts = (v ?? "").Split('.');
            var r = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                int val; string digits = "";
                foreach (char c in parts[i]) { if (char.IsDigit(c)) digits += c; else break; }
                int.TryParse(digits, out val); r[i] = val;
            }
            return r;
        }

        // OpenUrl مُعرّفة مرّة واحدة في Program.cs (static) وتُستخدم من هنا.

        // ===== تحديث تلقائي كامل: تنزيل الـexe الجديد واستبداله عبر سكربت ثم إعادة التشغيل =====
        async System.Threading.Tasks.Task DownloadAndInstall(string exeUrl, string version, string htmlUrl, string sha256Url = "")
        {
            string exePath;
            try { exePath = Environment.ProcessPath; }
            catch { exePath = Application.ExecutablePath; }

            // يعمل فقط على ملف exe (النشر single-file). في وضع التطوير نفتح الصفحة بدل ذلك.
            if (string.IsNullOrEmpty(exePath) || !exePath.ToLowerInvariant().EndsWith(".exe"))
            {
                OpenUrl(!string.IsNullOrWhiteSpace(htmlUrl) ? htmlUrl : "https://github.com/" + GhOwner + "/" + GhRepo + "/releases/latest");
                return;
            }

            string tmpNew = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CenterPoint-Transfer-" + version + ".exe");
            try
            {
                try { baseTitle = "CENTER POINT — جاري تنزيل التحديث..."; Text = baseTitle; } catch { }
                CpLog("INFO", "بدء تنزيل تحديث: " + version);
                using (var http = new HttpClient())
                {
                    http.Timeout = TimeSpan.FromMinutes(15);
                    http.DefaultRequestHeaders.Add("User-Agent", "CenterPoint-Updater");
                    var bytes = await http.GetByteArrayAsync(exeUrl);
                    System.IO.File.WriteAllBytes(tmpNew, bytes);

                    // تحقق تشفيري من بصمة SHA-256 قبل التشغيل — إلزامي: بدون بصمة صحيحة ما يتثبت شي
                    if (string.IsNullOrEmpty(sha256Url))
                    {
                        try { System.IO.File.Delete(tmpNew); } catch { }
                        CpLog("ERR", "لا توجد بصمة منشورة لهذا الإصدار — أُلغي التحديث.");
                        throw new Exception("ما لگينا بصمة (SHA-256) لملف التحديث، فأُلغي التثبيت لحمايتك.");
                    }
                    {
                        string expectedRaw = "";
                        try { expectedRaw = await http.GetStringAsync(sha256Url); } catch { }
                        // ملف البصمة قد يكون "HASH" أو "HASH  filename"
                        string expected = (expectedRaw ?? "").Trim();
                        int sp = expected.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
                        if (sp > 0) expected = expected.Substring(0, sp);
                        expected = expected.Trim().ToLowerInvariant();

                        string actual;
                        using (var sha = System.Security.Cryptography.SHA256.Create())
                            actual = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();

                        if (expected.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(expected, "^[0-9a-f]{64}$"))
                        {
                            try { System.IO.File.Delete(tmpNew); } catch { }
                            CpLog("ERR", "بصمة التحديث غير صالحة أو ما انقرت — أُلغي التحديث.");
                            throw new Exception("تعذّرت قراءة بصمة ملف التحديث (SHA-256)، فأُلغي التثبيت لحمايتك.");
                        }
                        if (expected != actual)
                        {
                            try { System.IO.File.Delete(tmpNew); } catch { }
                            CpLog("ERR", "فشل تحقق بصمة التحديث: متوقّع " + expected.Substring(0, 12) + "… ≠ فعلي " + actual.Substring(0, 12) + "…");
                            throw new Exception("فشل التحقق من بصمة ملف التحديث (SHA-256). أُلغي التثبيت لحمايتك.");
                        }
                        CpLog("INFO", "تحقق البصمة ناجح (SHA-256) — الملف سليم.");
                    }
                }
                if (new System.IO.FileInfo(tmpNew).Length < 1024 * 100)
                    throw new Exception("ملف التحديث صغير/تالف.");

                // سكربت يستبدل الملف بعد إغلاق البرنامج ثم يعيد التشغيل
                int pid = Process.GetCurrentProcess().Id;
                string bat = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cp_update.bat");
                var sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("chcp 65001 >nul");
                sb.AppendLine(":wait");
                sb.AppendLine("tasklist /fi \"PID eq " + pid + "\" | find \"" + pid + "\" >nul && (ping -n 2 127.0.0.1 >nul & goto wait)");
                sb.AppendLine("ping -n 2 127.0.0.1 >nul");
                sb.AppendLine("copy /y \"" + exePath + "\" \"" + exePath + ".bak\" >nul");
                sb.AppendLine("copy /y \"" + tmpNew + "\" \"" + exePath + "\" >nul || copy /y \"" + exePath + ".bak\" \"" + exePath + "\" >nul");
                sb.AppendLine("del \"" + tmpNew + "\" >nul 2>&1");
                sb.AppendLine("start \"\" \"" + exePath + "\"");
                sb.AppendLine("del \"%~f0\"");
                System.IO.File.WriteAllText(bat, sb.ToString(), new System.Text.UTF8Encoding(false));

                // 13.9.1: آخر تحقق قبل الإغلاق — لا نغلق البرنامج وسط نقل/نسخ جارٍ
                if (opBusy)
                {
                    try { System.IO.File.Delete(tmpNew); } catch { }
                    try { System.IO.File.Delete(bat); } catch { }
                    throw new Exception("بدأت عملية (" + opName + ") أثناء التنزيل — أُجّل التثبيت حتى لا تنقطع. أعد فحص التحديثات بعد انتهائها.");
                }
                CpLog("INFO", "تثبيت التحديث " + version + " وإعادة التشغيل");
                Process.Start(new ProcessStartInfo { FileName = bat, UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
                try { Application.Exit(); } catch { }
                try { Environment.Exit(0); } catch { }
            }
            catch (Exception ex)
            {
                try { baseTitle = "CENTER POINT TRANSFER V" + CurrentVersion() + " PRO - سنتر بوينت"; Text = baseTitle; } catch { }
                ErrBox("تعذّر التحديث التلقائي: " + ex.Message + "\r\nيمكنك التحميل يدوياً من صفحة الإصدار.");
                OpenUrl(!string.IsNullOrWhiteSpace(htmlUrl) ? htmlUrl : "https://github.com/" + GhOwner + "/" + GhRepo + "/releases/latest");
            }
        }
    }
}
