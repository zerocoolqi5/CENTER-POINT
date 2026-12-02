// -*- coding: utf-8 -*-
// Center Point - محرك العمليات الموحّد (ADB / MTP / التحقق / التقارير) — partial class
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Text.Json;

namespace CenterPoint
{
    public partial class MainForm
    {
        // ======================= المحرّك الموحّد: أدوات MTP للنقل =======================
        // تسلسل عمليات MTP (Shell32 غير آمن للتوازي على نفس الجهاز)
        static readonly object MtpGate = new object();

        // تشغيل عمل COM على خيط STA والانتظار حتى ينتهي (Shell32 يتطلب STA)
        void StaInvoke(Action work)
        {
            Exception err = null;
            var th = new System.Threading.Thread(() => { try { work(); } catch (Exception ex) { err = ex; } });
            th.SetApartmentState(System.Threading.ApartmentState.STA);
            th.IsBackground = true;
            th.Start();
            th.Join();
            if (err != null) throw err;
        }

        static string SafeName(string s)
        {
            if (s == null) return "_";
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s;
        }

        static string EngName(string eng)
        {
            if (eng == "adb") return "ADB (كامل/سريع)";
            if (eng == "mtp") return "MTP (وسائط)";
            return "Apple (AFC)";
        }

        // ما يدعمه كل وضع اتصال (صور/فيديو/صوت/مستندات/جهات اتصال)
        static string CapsLine(string eng)
        {
            if (eng == "adb") return "صور ✔  فيديو ✔  صوت ✔  مستندات ✔  جهات اتصال ✔";
            if (eng == "mtp") return "صور ✔  فيديو ✔  صوت ✔  مستندات ✔  جهات اتصال ✘ (تحتاج ADB)";
            return "صور ✔  فيديو ✔  مستندات ✔  جهات اتصال (VCF يدوي)";
        }

        // إيجاد عنصر جهاز MTP بالاسم ضمن «هذا الكمبيوتر»
        dynamic MtpDeviceItemByName(dynamic sh, string name)
        {
            dynamic pc = sh.NameSpace(17);
            foreach (dynamic it in pc.Items())
            {
                bool isF = false; string path = "", nm = "";
                try { isF = it.IsFolder; path = (string)it.Path; nm = (string)it.Name; } catch { }
                if (isF && path != null && path.StartsWith("::") && nm == name) return it;
            }
            return null;
        }

        // جذر المخزن الأول داخل جهاز MTP (التخزين الداخلي عادةً)
        dynamic MtpStorageRoot(dynamic deviceFolder)
        {
            foreach (dynamic st in deviceFolder.Items())
            { try { if (st.IsFolder) return st.GetFolder; } catch { } }
            return null;
        }

        // التنقّل إلى مسار أندرويد (/sdcard/DCIM ...) داخل MTP، مع إنشائه عند الحاجة
        dynamic MtpNavigate(dynamic deviceFolder, string androidPath, bool create)
        {
            dynamic cur = MtpStorageRoot(deviceFolder);
            if (cur == null) return null;
            string rel = (androidPath ?? "").Replace("/sdcard/", "").Replace("/sdcard", "").Trim('/');
            if (string.IsNullOrWhiteSpace(rel)) return cur;
            foreach (var seg in rel.Split('/'))
            {
                if (string.IsNullOrEmpty(seg)) continue;
                dynamic next = null;
                foreach (dynamic it in cur.Items())
                { try { if (it.IsFolder && (string)it.Name == seg) { next = it.GetFolder; break; } } catch { } }
                if (next == null)
                {
                    if (!create) return null;
                    try { cur.NewFolder(seg); } catch { }
                    foreach (dynamic it in cur.Items())
                    { try { if (it.IsFolder && (string)it.Name == seg) { next = it.GetFolder; break; } } catch { } }
                    if (next == null) return null;
                }
                cur = next;
            }
            return cur;
        }

        // قراءة مجلد من جهاز MTP إلى مجلد محلي (يحافظ على البنية)
        (bool ok, string outp) ReadFolderMtp(Device dev, string androidPath, string local)
        {
            bool ok = false; string msg = "";
            try
            {
                StaInvoke(() =>
                {
                    lock (MtpGate)
                    {
                        dynamic sh = ShellApp();
                        dynamic devItem = MtpDeviceItemByName(sh, dev.Model);
                        if (devItem == null) { msg = "جهاز MTP غير موجود — تأكد من وضع «نقل الملفات»."; ok = false; return; }
                        // نفرّق بين «تخزين غير متاح» (فشل) و«المجلد غير موجود» (فارغ شرعي)
                        dynamic root = MtpStorageRoot(devItem.GetFolder);
                        if (root == null)
                        {
                            msg = "تعذّر الوصول إلى تخزين الجهاز عبر MTP (قد يكون الهاتف مقفلاً أو بوضع «شحن فقط»). افتح قفل الهاتف واختر «نقل الملفات» ثم أعد المحاولة.";
                            ok = false; return;   // ليست نتيجة فارغة ناجحة — بل فشل وصول
                        }
                        dynamic src = MtpNavigate(devItem.GetFolder, androidPath, false);
                        if (src == null) { ok = true; msg = "المجلد غير موجود على الجهاز (لا توجد ملفات من هذا النوع)"; return; } // المجلد فعلاً غير موجود = فارغ شرعي
                        Directory.CreateDirectory(local);
                        MtpCopyFolderOut(sh, src, local);
                        ok = true;
                    }
                });
            }
            catch (Exception ex) { return (false, ex.Message); }
            return (ok, msg);
        }

        // نسخ محتوى مجلد MTP (متضمّناً المجلدات الفرعية) إلى مجلد محلي
        // 13.9.1: مهلة كل ملف تتناسب مع حجمه، وفشل ملف واحد ما يوقف القسم كاملاً (يُسجَّل ويُحذف الجزء الناقص)
        void MtpCopyFolderOut(dynamic sh, dynamic folder, string localDir)
        {
            Directory.CreateDirectory(localDir);
            dynamic ns = sh.NameSpace(localDir);
            foreach (dynamic it in folder.Items())
            {
                if (xferCancel) return;
                bool isF = false; string nm = "";
                try { isF = it.IsFolder; nm = (string)it.Name; } catch { continue; }
                if (isF)
                {
                    dynamic sub = null; try { sub = it.GetFolder; } catch { }
                    if (sub != null) MtpCopyFolderOut(sh, sub, Path.Combine(localDir, SafeName(nm)));
                }
                else
                {
                    long srcSz = MtpItemSize(it);
                    int secs = FileTimeoutMs(srcSz < 0 ? 0 : srcSz) / 1000;
                    string copied = null;
                    try
                    {
                        ns.CopyHere(it, 0x214);
                        copied = MtpWaitFile(localDir, nm, secs, srcSz);
                    }
                    catch (Exception ex) { LogError("MTP read", nm + " | " + ex.Message); }
                    if (copied == null)
                    {
                        if (xferCancel) return;
                        LogError("MTP read", nm + " | لم يكتمل النسخ (المهلة " + secs + " ثانية)");
                        try { File.Delete(Path.Combine(localDir, nm)); } catch { }
                        lock (xReadFailedLock) xReadFailed.Add(nm);
                    }
                }
            }
        }

        // حجم عنصر MTP بدقة 64-بت (FolderItem.Size هو 32-بت ويخطئ للملفات ≥ 2 جيجا)
        static long MtpItemSize(dynamic it)
        {
            try { object v = it.ExtendedProperty("System.Size"); if (v != null) { long l = Convert.ToInt64(v); if (l >= 0) return l; } } catch { }
            try { object v2 = it.Size; if (v2 != null) { long l2 = Convert.ToInt64(v2); if (l2 >= 0) return l2; } } catch { }
            return -1;
        }

        // كتابة قسم كامل إلى جهاز MTP (نسخة + تحقق بالحجم). ترجع true إذا أُلغيت العملية.
        // 13.9.1: نفس الاسم + نفس الحجم = تخطّي (موجود مسبقاً)؛ حجم مختلف = حفظ باسم "name (1).ext" — بدون كتابة فوق أي ملف.
        bool MtpWriteCategory(Device dev, string androidPath, string localRoot, string[] files,
                              Action<string, bool, long> onFile, Func<bool> cancel)
        {
            bool cancelled = false;
            int reported = 0;
            Action<string, bool, long> report = (n, o, b) => { reported++; onFile(n, o, b); };
            try
            {
                StaInvoke(() =>
                {
                    lock (MtpGate)
                    {
                        dynamic sh = ShellApp();
                        dynamic devItem = MtpDeviceItemByName(sh, dev.Model);
                        if (devItem == null)
                        {
                            foreach (var f in files) { long z = 0; try { z = new FileInfo(f).Length; } catch { } report(Path.GetFileName(f), false, z); }
                            return;
                        }
                        dynamic deviceFolder = devItem.GetFolder;
                        var folderCache = new Dictionary<string, object>();
                        var namesCache = new Dictionary<string, Dictionary<string, long>>();   // أسماء/أحجام الوجهة تُقرأ مرة واحدة لكل مجلد
                        foreach (var f0 in files)
                        {
                            if (cancel()) { cancelled = true; return; }
                            string f = f0;
                            string name = Path.GetFileName(f);
                            long sz = 0; try { sz = new FileInfo(f).Length; } catch { }
                            string rel = f.Substring(localRoot.Length).TrimStart('\\', '/').Replace('\\', '/');
                            int slash = rel.LastIndexOf('/');
                            string relDir = slash > 0 ? rel.Substring(0, slash) : "";
                            string destPath = string.IsNullOrWhiteSpace(relDir) ? androidPath : androidPath + "/" + relDir;
                            dynamic destFolder;
                            if (folderCache.ContainsKey(destPath)) destFolder = folderCache[destPath];
                            else { destFolder = MtpNavigate(deviceFolder, destPath, true); folderCache[destPath] = (object)destFolder; }
                            if (destFolder == null) { report(name, false, sz); continue; }
                            try
                            {
                                Dictionary<string, long> existing;
                                if (!namesCache.TryGetValue(destPath, out existing))
                                {
                                    existing = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                                    foreach (dynamic eit in destFolder.Items())
                                    {
                                        try { existing[(string)eit.Name] = MtpItemSize(eit); }
                                        catch { }
                                    }
                                    namesCache[destPath] = existing;
                                }
                                long esz;
                                if (existing.TryGetValue(name, out esz))
                                {
                                    if (esz == sz)
                                    {
                                        Log("  ↷ موجود مسبقاً بنفس الاسم والحجم — تخطّي: " + name);
                                        report(name, true, sz);
                                        continue;
                                    }
                                    string dir = Path.GetDirectoryName(f);
                                    string newName = UniqueName(name, c => existing.ContainsKey(c) || File.Exists(Path.Combine(dir, c)));
                                    string nf = Path.Combine(dir, newName);
                                    File.Move(f, nf);
                                    Log("  ✎ اسم مكرر بحجم مختلف — حُفظ باسم جديد: " + name + " → " + newName);
                                    f = nf; name = newName;
                                }
                                dynamic localNs = sh.NameSpace(Path.GetDirectoryName(f));
                                dynamic localItem = localNs.ParseName(name);
                                if (localItem == null) { report(name, false, sz); continue; }
                                destFolder.CopyHere(localItem, 0x214);
                                bool okv = MtpDestHas(destFolder, name, sz, Math.Max(180, FileTimeoutMs(sz) / 1000));
                                existing[name] = okv ? sz : -1;
                                if (!okv && cancel()) { cancelled = true; return; }
                                report(name, okv, sz);
                            }
                            catch (Exception ex) { LogError("MTP write", name + " | " + ex.Message); report(name, false, sz); }
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                // 13.9.1: لا نبتلع الخطأ بصمت — كل ملف لم يُبلَّغ عنه يُحتسب فاشلاً حتى يطابق العدّاد الإجمالي
                LogError("MTP write", ex.Message);
                for (int i = reported; i < files.Length; i++) { long z = 0; try { z = new FileInfo(files[i]).Length; } catch { } onFile(Path.GetFileName(files[i]), false, z); }
            }
            return cancelled;
        }

        // ============ مشترك ============
        void Log(string m) { if (log.InvokeRequired) { log.BeginInvoke(new Action(() => Log(m))); return; } log.AppendText(m + "\r\n"); }
        void SetProgress(double p) { if (bar.InvokeRequired) { bar.BeginInvoke(new Action(() => SetProgress(p))); return; } int v = (int)Math.Max(0, Math.Min(100, p)); bar.Value = v; lblPct.Text = v + "%"; }

        volatile bool _refreshing;

        // تحديث غير متزامن: الكشف (adb/MTP) على خيط خلفي كي لا تتجمّد الواجهة
        void Refresh2(Action after = null)
        {
            if (cbSrc != null && cbSrc.InvokeRequired) { cbSrc.BeginInvoke(new Action(() => Refresh2(after))); return; }
            if (_refreshing) { if (after != null) after(); return; }
            _refreshing = true;
            try { Log("جاري تحديث الأجهزة..."); } catch { }
            System.Threading.Tasks.Task.Run(() =>
            {
                List<Device> devs;
                try { devs = Devices.All(); } catch { devs = new List<Device>(); }
                try
                {
                    if (IsHandleCreated) BeginInvoke(new Action(() => { ApplyDevices(devs); _refreshing = false; if (after != null) after(); }));
                    else { _refreshing = false; }
                }
                catch { _refreshing = false; }
            });
        }

        // تعبئة القوائم — تعمل على خيط الواجهة فقط
        void ApplyDevices(List<Device> devs)
        {
            devices = devs ?? new List<Device>();
            var labels = devices.Select(d => (object)d.ToString()).ToArray();
            cbSrc.Items.Clear(); cbDst.Items.Clear(); cbDev.Items.Clear();
            galSrc.Items.Clear(); galDst.Items.Clear(); bkDev.Items.Clear();
            appSrc.Items.Clear(); appDst.Items.Clear(); accDev.Items.Clear(); fmDev.Items.Clear();
            cbSrc.Items.AddRange(labels); cbDst.Items.AddRange(labels); cbDev.Items.AddRange(labels);
            galSrc.Items.AddRange(labels); galDst.Items.AddRange(labels); bkDev.Items.AddRange(labels);
            appSrc.Items.AddRange(labels); appDst.Items.AddRange(labels); accDev.Items.AddRange(labels); fmDev.Items.AddRange(labels);
            if (devices.Count >= 1) { cbSrc.SelectedIndex = 0; cbDev.SelectedIndex = 0; galSrc.SelectedIndex = 0; bkDev.SelectedIndex = 0; appSrc.SelectedIndex = 0; accDev.SelectedIndex = 0; fmDev.SelectedIndex = 0; }
            if (devices.Count >= 2) { cbDst.SelectedIndex = 1; galDst.SelectedIndex = 1; appDst.SelectedIndex = 1; }
            int na = devices.Count(d => d.Kind == "android"), ni = devices.Count(d => d.Kind == "ios"), nm = devices.Count(d => d.Kind == "mtp");
            Log("الأجهزة المتصلة: " + na + " أندرويد (ADB)، " + ni + " آيفون، " + nm + " MTP.");
            if (nm > 0) Log("📟 جهاز MTP = أندرويد بوضع «نقل الملفات» (وسائط فقط). 📱 ADB = نقل كامل وسريع.");
            if (Devices.Unauthorized > 0) Log("⚠ " + Devices.Unauthorized + " جهاز غير مصرّح — افتح الموبايل واضغط «السماح بتصحيح USB».");
            if (Devices.Offline > 0) Log("⚠ " + Devices.Offline + " جهاز غير متصل (offline) — افصل الكيبل وأعد توصيله.");
            if (devices.Count < 2) Log("⚠ للنقل تحتاج جهازين. فعّل USB Debugging/الوثوق.");
            RefreshHome();
        }

        // تحذير صريح: الكتابة على الآيفون تجريبية وقد لا تعمل بالكامل (قيود آبل)
        bool ConfirmIosWrite()
        {
            return MessageBox.Show(
                "⚠ إدخال الصور/الملفات إلى الآيفون ميزة تجريبية وغير مضمونة بالكامل بسبب قيود آبل، وقد لا تظهر في تطبيق الصور.\n\n" +
                "للنتيجة المضمونة استخدم iCloud أو AirDrop.\n\nهل تريد المتابعة على أي حال؟",
                "تنبيه - وجهة آيفون", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        }

        void Start()
        {
            if (cbSrc.SelectedIndex < 0 || cbDst.SelectedIndex < 0) { MessageBox.Show("اختر المصدر والوجهة."); return; }
            if (cbSrc.SelectedIndex == cbDst.SelectedIndex) { MessageBox.Show("لازم جهازين مختلفين."); return; }
            var sel = transferSel.ToList();
            if (sel.Count == 0) { MessageBox.Show("اختر نوع بيانات واحد على الأقل."); return; }
            var s = devices[cbSrc.SelectedIndex]; var d = devices[cbDst.SelectedIndex];
            if (d.Kind == "ios" && !ConfirmIosWrite()) return;
            if (!BeginOp("نقل البيانات")) return;
            // 13.9.1: لكل عملية نقل رمز إلغاء خاص بها — عملية جديدة ما تلغي «الإلغاء» ولا تتداخل مع عملية قديمة.
            // القفل (BeginOp) يبقى محجوزاً حتى تنتهي العملية فعلاً (finally داخل Transfer).
            var cts = new System.Threading.CancellationTokenSource();
            xferCts = cts; xferRunning = true;
            btnStart.Enabled = false; btnStart.Text = "جاري النقل...";
            SetProgress(0);
            Task.Run(() => Transfer(s, d, sel, cts));
        }

        void HandleContacts(Device s, Device d)
        {
            Log("── جهات الاتصال / الأسماء ──");
            if (s.Kind == "mtp") { Log("  جهات الاتصال تحتاج ADB (فعّل «تصحيح USB»). غير متاحة عبر MTP."); return; }
            if (s.Kind != "android") { Log("  قراءة الأسماء من الآيفون غير مدعومة. شاركها كملف vcf عبر AirDrop."); return; }
            string exports = ExportsDir;
            string vcf = Path.Combine(exports, "CenterPoint_Contacts.vcf");
            Log("  قراءة الأسماء من المصدر...");
            var r = Shell.Run("adb", Shell.AdbShell(s.Id, "content query --uri content://com.android.contacts/data --where " + Shell.Sh("mimetype='vnd.android.cursor.item/phone_v2'") + " --projection display_name:data1"));
            if (!r.ok) { Log("  فشل: " + Trim(r.outp)); return; }
            var people = new Dictionary<string, List<string>>();
            foreach (var line in r.outp.Replace("\r", "").Split('\n'))
            {
                var m = Regex.Match(line, @"display_name=(.*?),\s*data1=(.*?)\s*$");
                if (!m.Success) continue;
                string name = m.Groups[1].Value.Trim(), num = m.Groups[2].Value.Trim();
                if (name == "" || num == "" || name == "null") continue;
                if (!people.ContainsKey(name)) people[name] = new List<string>();
                if (!people[name].Contains(num)) people[name].Add(num);
            }
            if (people.Count == 0) { Log("  لم يتم العثور على أسماء."); return; }
            var sb = new StringBuilder();
            foreach (var kv in people)
            {
                sb.AppendLine("BEGIN:VCARD"); sb.AppendLine("VERSION:3.0"); sb.AppendLine("FN:" + kv.Key);
                foreach (var n in kv.Value) sb.AppendLine("TEL;TYPE=CELL:" + n);
                sb.AppendLine("END:VCARD");
            }
            File.WriteAllText(vcf, sb.ToString(), new UTF8Encoding(false));
            Log("  تم تصدير " + people.Count + " اسم ← نسخة في مجلد exports");
            if (d.Kind == "android")
            {
                string remote = "/sdcard/Download/CenterPoint_Contacts.vcf";
                var p1 = Shell.Run("adb", "-s " + d.Id + " push " + Shell.Q(vcf) + " " + remote);
                if (!p1.ok) { Log("  فشل الإرسال: " + Trim(p1.outp)); return; }
                Shell.Run("adb", Shell.AdbShell(d.Id, "am start -a android.intent.action.VIEW -d " + Shell.Sh("file://" + remote) + " -t text/x-vcard"));
                Log("  ✔ افتح شاشة جهاز الوجهة واضغط (استيراد/موافق).");
            }
            else Log("  الوجهة آيفون: أرسل ملف exports بـ AirDrop وافتحه ليستورد.");
        }

        void SaveReport(Device s, Device d, int total, int ok, int fail, List<string> failed)
        {
            try
            {
                string exports = ExportsDir;
                string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm");
                string path = Path.Combine(exports, "CenterPoint_Report_" + stamp + ".txt");
                var sb = new StringBuilder();
                sb.AppendLine("تقرير نقل البيانات - سنتر بوينت");
                sb.AppendLine("التاريخ: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
                sb.AppendLine("من: " + s.Model);
                sb.AppendLine("إلى: " + d.Model);
                sb.AppendLine("----------------------------------------");
                sb.AppendLine("الإجمالي: " + total + "  |  نجح: " + ok + "  |  فشل: " + fail);
                if (fail > 0) { sb.AppendLine("الملفات الفاشلة:"); foreach (var x in failed) sb.AppendLine("  - " + x); }
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            }
            catch { }
        }

        static string FmtSize(long b)
        {
            if (b >= 1073741824L) return (b / 1073741824.0).ToString("0.0") + " GB";
            if (b >= 1048576L) return (b / 1048576.0).ToString("0.0") + " MB";
            if (b >= 1024L) return (b / 1024.0).ToString("0.0") + " KB";
            return b + " B";
        }

        string SaveReportDetailed(Device s, Device d, int total, int ok, int fail, long bytes, double secs,
                                  List<(string name, int total, int ok, int fail, long bytes)> cats, List<string> failed)
        {
            try
            {
                string exports = ExportsDir;
                string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
                string path = Path.Combine(exports, "CenterPoint_Report_" + stamp + ".txt");
                var sb = new StringBuilder();
                sb.AppendLine("========================================");
                sb.AppendLine("     تقرير نقل البيانات - CENTER POINT");
                sb.AppendLine("========================================");
                string sEng = s.Kind == "ios" ? "ios" : (s.Kind == "mtp" ? "mtp" : "adb");
                string dEng = d.Kind == "ios" ? "ios" : (d.Kind == "mtp" ? "mtp" : "adb");
                sb.AppendLine("التاريخ: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("من:  " + s.Model + "   (" + s.Id + ")   [" + EngName(sEng) + "]");
                sb.AppendLine("إلى: " + d.Model + "   (" + d.Id + ")   [" + EngName(dEng) + "]");
                sb.AppendLine("وضع النقل: المصدر " + EngName(sEng) + "  →  الوجهة " + EngName(dEng));
                sb.AppendLine("قدرات الوجهة: " + CapsLine(dEng));
                sb.AppendLine("----------------------------------------");
                sb.AppendLine("تفصيل الأقسام:");
                foreach (var c in cats)
                    sb.AppendLine(string.Format("   - {0}: {1}/{2} ملف   ({3}){4}",
                        c.name, c.ok, c.total, FmtSize(c.bytes), c.fail > 0 ? "   فشل " + c.fail : ""));
                sb.AppendLine("----------------------------------------");
                sb.AppendLine("الإجمالي:     " + total + " ملف");
                sb.AppendLine("نجح:         " + ok);
                sb.AppendLine("فشل:         " + fail);
                double okRate = total > 0 ? (ok * 100.0 / total) : 0;
                sb.AppendLine("نسبة النجاح:  " + okRate.ToString("0.0") + "%");
                sb.AppendLine("الحجم الكلي:  " + FmtSize(bytes));
                sb.AppendLine("المدة:        " + (int)secs + " ثانية");
                if (secs > 0)
                {
                    sb.AppendLine("متوسط السرعة: " + FmtSize((long)(bytes / secs)) + "/ثانية  (" + (bytes / 1024.0 / 1024.0 / Math.Max(secs, 0.001)).ToString("0.0") + " ميجابايت/ث)");
                    sb.AppendLine("ملفات/ثانية:  " + (ok / Math.Max(secs, 0.001)).ToString("0.0"));
                }
                sb.AppendLine("التحقق:       تمّ فحص حجم كل ملف على الوجهة (ليس عيّنات).");
                if (fail > 0)
                {
                    sb.AppendLine("----------------------------------------");
                    sb.AppendLine("الملفات الفاشلة (" + failed.Count + "):");
                    foreach (var x in failed) sb.AppendLine("   x " + x);
                }
                // آخر الأخطاء المسجّلة
                try
                {
                    string el = Path.Combine(exports, "errors.log");
                    if (File.Exists(el))
                    {
                        var lines = File.ReadAllLines(el).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                        if (lines.Count > 0)
                        {
                            sb.AppendLine("----------------------------------------");
                            sb.AppendLine("آخر الأخطاء المسجّلة (" + Math.Min(10, lines.Count) + " من " + lines.Count + "):");
                            foreach (var ln in lines.Skip(Math.Max(0, lines.Count - 10))) sb.AppendLine("   ! " + ln);
                        }
                    }
                }
                catch { }
                sb.AppendLine("========================================");
                sb.AppendLine("سنتر بوينت للاتصالات");
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
                try { AppendTransferHistory(s, d, total, ok, fail, bytes, secs); } catch { }
                return path;
            }
            catch { return null; }
        }

        public class TransferHist
        {
            public string Date { get; set; }
            public string From { get; set; }
            public string To { get; set; }
            public int Total { get; set; }
            public int Ok { get; set; }
            public int Fail { get; set; }
            public long Bytes { get; set; }
            public double Secs { get; set; }
        }

        string TransferHistJson { get => Path.Combine(ExportsDir, "transfer_history.json"); }

        // سجل نقل تراكمي — إضافة فقط، لا يؤثر على محرك النقل
        void AppendTransferHistory(Device s, Device d, int total, int ok, int fail, long bytes, double secs)
        {
            List<TransferHist> hist;
            try { hist = File.Exists(TransferHistJson) ? (System.Text.Json.JsonSerializer.Deserialize<List<TransferHist>>(File.ReadAllText(TransferHistJson)) ?? new List<TransferHist>()) : new List<TransferHist>(); }
            catch { hist = new List<TransferHist>(); }
            hist.Insert(0, new TransferHist { Date = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), From = s != null ? s.Model : "", To = d != null ? d.Model : "", Total = total, Ok = ok, Fail = fail, Bytes = bytes, Secs = secs });
            if (hist.Count > 500) hist = hist.Take(500).ToList();
            try { File.WriteAllText(TransferHistJson, System.Text.Json.JsonSerializer.Serialize(hist, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(true)); }
            catch { }
        }

        // إحصائية النقل التراكمية (مدى الحياة)
        void TransferStats()
        {
            try
            {
                List<TransferHist> hist = File.Exists(TransferHistJson) ? (System.Text.Json.JsonSerializer.Deserialize<List<TransferHist>>(File.ReadAllText(TransferHistJson)) ?? new List<TransferHist>()) : new List<TransferHist>();
                if (hist.Count == 0) { MessageBox.Show("لا يوجد سجل نقل بعد. أكمل عملية نقل وستُحتسب هنا.", "إحصائية النقل", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                int ops = hist.Count, files = hist.Sum(h => h.Ok), fails = hist.Sum(h => h.Fail);
                long bytes = hist.Sum(h => h.Bytes); double secs = hist.Sum(h => h.Secs);
                int totalFiles = hist.Sum(h => h.Total);
                double rate = totalFiles > 0 ? (files * 100.0 / totalFiles) : 0;
                var msg = "عدد عمليات النقل: " + ops + "\r\n" +
                          "إجمالي الملفات المنقولة: " + files + "\r\n" +
                          "ملفات فشلت: " + fails + "\r\n" +
                          "نسبة النجاح: " + rate.ToString("0.0") + "%\r\n" +
                          "الحجم الكلي المنقول: " + FmtSize(bytes) + "\r\n" +
                          "إجمالي الوقت: " + (int)(secs / 60) + " دقيقة\r\n" +
                          "آخر نقل: " + hist[0].Date + " — من " + hist[0].From + " إلى " + hist[0].To;
                MessageBox.Show(msg, "📊 إحصائية النقل التراكمية", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { ErrBox("تعذّر قراءة إحصائية النقل: " + ex.Message); }
        }

        // ======== 13.9.1: مهل زمنية تتناسب مع الحجم ========
        // ملف واحد: 120 ثانية + ثانية لكل 8 ميجابايت (حد أقصى ساعتان)
        static int FileTimeoutMs(long bytes)
        {
            long ms = 120000L + Math.Max(0L, bytes) / (8L * 1024 * 1024) * 1000L;
            return (int)Math.Min(ms, 7200000L);
        }
        // قسم كامل: 10 دقائق + ثانية لكل 8 ميجابايت (حد أقصى 24 ساعة). الحجم غير معروف = 24 ساعة (الإلغاء متاح دائماً)
        static int CatTimeoutMs(long bytes)
        {
            if (bytes < 0) return 86400000;
            long ms = 600000L + bytes / (8L * 1024 * 1024) * 1000L;
            return (int)Math.Min(ms, 86400000L);
        }

        // المساحة الحرة على قرص مسار معيّن (‎-1 = غير معروف)
        static long DriveFreeBytes(string path)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))).AvailableFreeSpace; } catch { return -1; }
        }

        // حجم مجلد على جهاز ADB بالبايت (‎-1 = غير معروف/غير موجود)
        static long AdbDirBytes(Device d, string path)
        {
            var r = Shell.Run("adb", Shell.AdbShell(d.Id, "du -sk " + Shell.Sh(path)), 300000);
            var m = Regex.Match(r.outp ?? "", @"^\s*(\d+)\s", RegexOptions.Multiline);
            long kb;
            if (m.Success && long.TryParse(m.Groups[1].Value, out kb)) return kb * 1024L;
            return -1;
        }

        // اسم بديل غير مستخدم: "name (1).ext", "name (2).ext" ...
        static string UniqueName(string name, Func<string, bool> taken)
        {
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int n = 1; n < 10000; n++) { string c = stem + " (" + n + ")" + ext; if (!taken(c)) return c; }
            return stem + " (" + Guid.NewGuid().ToString("N").Substring(0, 6) + ")" + ext;
        }

        // قائمة ملفات الوجهة (ADB) مع أحجامها. null = تعذّرت القراءة (نتوقف بأمان بدل الكتابة فوق ملفات موجودة)
        static Dictionary<string, long> AdbRemoteSizes(Device d, string dir)
        {
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);   // التخزين المشترك بأندرويد لا يميّز حالة الأحرف
            var r = Shell.Run("adb", Shell.AdbShell(d.Id, "find " + Shell.Sh(dir) + " -type f -exec stat -c '%s|%n' {} +"), 300000);
            string o = r.outp ?? "";
            if (!r.ok && !o.Contains("No such file")) return null;
            foreach (var ln in o.Replace("\r", "").Split('\n'))
            {
                int bar = ln.IndexOf('|'); if (bar <= 0) continue;
                long sz; if (long.TryParse(ln.Substring(0, bar).Trim(), out sz)) map[ln.Substring(bar + 1)] = sz;
            }
            return map;
        }

        // 13.9.1: سياسة الأسماء المتكررة (ADB) تُطبَّق على المجلد المؤقت قبل الدفع:
        // نفس الاسم + نفس الحجم = تخطّي (موجود مسبقاً)؛ حجم مختلف = إعادة تسمية إلى "name (1).ext". لا كتابة فوق أي ملف موجود.
        string[] AdbResolveNames(Device d, string destBase, string localBase, string[] files,
                                 out int skipped, out long skippedBytes, List<string> notes, List<string> failedOut)
        {
            skipped = 0; skippedBytes = 0;
            var existing = AdbRemoteSizes(d, destBase);
            if (existing == null)
            {
                foreach (var f in files) failedOut.Add(f);
                notes.Add("تعذّرت قراءة ملفات الوجهة — لم يُنقل هذا القسم حتى لا نكتب فوق ملفات موجودة.");
                return new string[0];
            }
            if (existing.Count == 0) return files;
            var taken = new HashSet<string>(existing.Keys, StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var f in files)
            {
                string rel = f.Substring(localBase.Length).TrimStart('\\', '/').Replace('\\', '/');
                string remote = destBase + "/" + rel;
                long lsz = 0; try { lsz = new FileInfo(f).Length; } catch { }
                long rsz;
                if (!existing.TryGetValue(remote, out rsz)) { taken.Add(remote); result.Add(f); continue; }
                if (rsz == lsz) { skipped++; skippedBytes += lsz; try { File.Delete(f); } catch { } continue; }
                string rdir = remote.Substring(0, remote.LastIndexOf('/'));
                string ldir = Path.GetDirectoryName(f);
                string newName = UniqueName(Path.GetFileName(f), c => taken.Contains(rdir + "/" + c) || File.Exists(Path.Combine(ldir, c)));
                try
                {
                    string nf = Path.Combine(ldir, newName);
                    File.Move(f, nf);
                    taken.Add(rdir + "/" + newName);
                    result.Add(nf);
                    notes.Add(Path.GetFileName(f) + " → " + newName);
                }
                catch { failedOut.Add(f); try { File.Delete(f); } catch { } }   // لا ندفعه باسمه الأصلي أبداً
            }
            return result.ToArray();
        }

        void Transfer(Device s, Device d, List<string> sel, System.Threading.CancellationTokenSource cts)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "cp_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<bool> cancel = () => cts.IsCancellationRequested;
            // 13.9.1: كل مسار خروج يرسل حالة نهائية لواجهة الويب (حتى لا تبقى معلّقة على «بدء النقل…»)
            bool finalPosted = false;
            Action<string, int, string> final = (st, dn, tt) =>
            {
                finalPosted = true;
                PostWeb(JsonSerializer.Serialize(new { type = "xdone", status = st, done = dn, toast = tt }));
            };
            lock (xReadFailedLock) xReadFailed.Clear();
            try
            {
                Directory.CreateDirectory(tmp);
                var t0 = DateTime.Now;
                xStart = t0; xTotal = 0; xDone = 0; xBytes = 0;
                Log(""); Log("من " + s.Model + "  ←  إلى " + d.Model + "  (" + t0.ToString("HH:mm:ss") + ")");
                // === المحرّك الموحّد: يكتشف مسار كل جهاز تلقائياً ويوجّه عبره (ADB / MTP / Apple) ===
                Log("🔀 المحرّك الموحّد — تحديد المسار تلقائياً لكل جهاز...");
                string sEng = s.Kind == "ios" ? "ios" : (s.Kind == "mtp" ? "mtp" : "adb");
                string dEng = d.Kind == "ios" ? "ios" : (d.Kind == "mtp" ? "mtp" : "adb");
                Log("   المصدر: " + EngName(sEng) + "   →   الوجهة: " + EngName(dEng));
                Log("   قدرات المصدر: " + CapsLine(sEng));
                Log("   قدرات الوجهة: " + CapsLine(dEng));
                // أجهزة ADB: تأكّد أنها ما زالت متصلة ومصرّحة
                if (sEng == "adb" || dEng == "adb")
                {
                    var adl = Shell.Run("adb", "devices", 15000);
                    bool srcOk = sEng != "adb" || Regex.IsMatch(adl.outp, Regex.Escape(s.Id) + @"\s+device");
                    bool dstOk = dEng != "adb" || Regex.IsMatch(adl.outp, Regex.Escape(d.Id) + @"\s+device");
                    // انقطاع لحظي؟ ننتظر عودة الجهاز بضع ثوانٍ قبل التوقّف
                    if (!srcOk && sEng == "adb") { Log("   ⏳ المصدر غير ظاهر — بانتظار عودته..."); srcOk = Devices.WaitForAdb(s, 8); }
                    if (!dstOk && dEng == "adb") { Log("   ⏳ الوجهة غير ظاهرة — بانتظار عودتها..."); dstOk = Devices.WaitForAdb(d, 8); }
                    if (!srcOk || !dstOk)
                    {
                        if (!srcOk) Log("   ⚠ المصدر غير متاح عبر ADB — فعّل «تصحيح USB» والسماح، أو اختر الجهاز بوضع 📟 MTP.");
                        if (!dstOk) Log("   ⚠ الوجهة غير متاحة عبر ADB — فعّل «تصحيح USB» والسماح، أو اختر الجهاز بوضع 📟 MTP.");
                        SetCurrent("⚠ جهاز ADB غير متصل");
                        LogError("المحرّك الموحّد", "ADB غير متاح: src=" + srcOk + " dst=" + dstOk);
                        final("⚠ جهاز ADB غير متصل", 0, "جهاز ADB غير متصل. فعّل تصحيح USB أو اختر الجهاز بوضع MTP.");
                        return;
                    }
                    Log("   ✔ ADB: نقل كامل وسريع متاح.");
                }
                if (sEng == "mtp" || dEng == "mtp")
                    Log("   ℹ MTP: وسائط وملفات فقط (جهات الاتصال تحتاج ADB). التحقق بالحجم مُفعّل.");

                bool didContacts = false;
                if (sel.Contains(CONTACTS)) { sel.Remove(CONTACTS); HandleContacts(s, d); didContacts = true; }

                var jobs = new List<Category>();
                foreach (var name in sel)
                {
                    var c = cats.FirstOrDefault(x => x.Name == name);
                    if (c == null) continue;
                    // MTP وأندرويد يستخدمان مسار /sdcard نفسه؛ الآيفون يستخدم مسار Apple
                    string sp = s.Kind == "ios" ? c.Ios : c.Android;
                    string dp = d.Kind == "ios" ? c.Ios : c.Android;
                    if (sp == null || dp == null) { Log("── " + name + " ── غير مدعوم، تخطّي."); continue; }
                    jobs.Add(c);
                }
                if (jobs.Count == 0)
                {
                    if (!didContacts) Log("لا يوجد قسم قابل للنقل.");
                    SetProgress(100); Log(""); Log("✅ انتهى.");
                    final(didContacts ? "✅ انتهى (جهات الاتصال)" : "لا يوجد قسم قابل للنقل", 0,
                          didContacts ? "انتهى تصدير جهات الاتصال — افتح الهاتف الهدف واضغط «استيراد»." : "لا يوجد قسم قابل للنقل بين هذين الجهازين.");
                    return;
                }

                // === 13.9.1: فحص مساحة الكمبيوتر (مجلد التجهيز المؤقت) قبل القراءة ===
                var srcSizes = new Dictionary<string, long>();
                if (s.Kind == "android")
                {
                    long srcBytes = 0;
                    foreach (var c in jobs) { long b = AdbDirBytes(s, c.Android); srcSizes[c.Name] = b; if (b > 0) srcBytes += b; }
                    long pcFree = DriveFreeBytes(tmp);
                    long margin = 512L * 1024 * 1024;
                    if (pcFree >= 0 && srcBytes + margin > pcFree)
                    {
                        string drv = ""; try { drv = Path.GetPathRoot(Path.GetFullPath(tmp)); } catch { }
                        Log(""); Log("⛔ مساحة الكمبيوتر (" + drv + ") لا تكفي لتجهيز النقل:");
                        Log("   المطلوب: " + FmtSize(srcBytes + margin) + "   |   المتاح: " + FmtSize(pcFree));
                        SetCurrent("⛔ مساحة الكمبيوتر غير كافية");
                        final("⛔ مساحة الكمبيوتر غير كافية", 0, "مساحة القرص " + drv + " لا تكفي: المطلوب " + FmtSize(srcBytes + margin) + " والمتاح " + FmtSize(pcFree) + ". فرّغ مساحة أو قلّل الأقسام.");
                        return;
                    }
                    if (pcFree >= 0) Log("✔ مساحة الكمبيوتر: المطلوب " + FmtSize(srcBytes) + " ضمن المتاح " + FmtSize(pcFree) + ".");
                }
                else Log("ℹ حجم المصدر غير معروف مسبقاً (MTP/آيفون) — تأكد من وجود مساحة كافية على قرص الكمبيوتر.");

                // === قراءة متوازية بحدّ آمن (مهمّتان كحدّ أقصى) لتفادي إرهاق USB ===
                var roots = new List<(Category cat, string local, string dp)>();
                var rootsLock = new object();
                Log("⚙ قراءة الأقسام (حتى مهمّتين معاً)...");
                PostXfer("جاري القراءة من المصدر…");
                using (var sem = new System.Threading.SemaphoreSlim(2))
                {
                    var tasks = new List<Task>();
                    foreach (var c in jobs)
                    {
                        var cc = c;
                        tasks.Add(Task.Run(() =>
                        {
                            sem.Wait();
                            try
                            {
                                if (cancel()) return;
                                string sp = s.Kind == "ios" ? cc.Ios : cc.Android;
                                string dp = d.Kind == "ios" ? cc.Ios : cc.Android;
                                if (s.Kind == "android")
                                {
                                    var chk = Shell.Run("adb", Shell.AdbShell(s.Id, "ls " + Shell.Sh(sp)));
                                    if (!chk.ok || chk.outp.Contains("No such file")) { Log("── " + cc.Name + " ── فارغ، تخطّي."); return; }
                                }
                                Log("── " + cc.Name + " ── جاري القراءة من المصدر...");
                                string local = Path.Combine(tmp, Regex.Replace(cc.Name, @"[^\w]", "_"));
                                long catBytes = srcSizes.ContainsKey(cc.Name) ? srcSizes[cc.Name] : -1;
                                var rd = ReadFolder(s, sp, local, catBytes, cancel);
                                if (cancel()) return;
                                if (!rd.ok) { Log("  فشل القراءة " + cc.Name + ": " + Trim(rd.outp)); LogError("قراءة/" + cc.Name, Trim(rd.outp)); return; }
                                lock (rootsLock) roots.Add((cc, local, dp));
                            }
                            catch (Exception exr) { Log("  فشل القراءة " + cc.Name + ": " + exr.Message); LogError("قراءة/" + cc.Name, exr.Message); }
                            finally { sem.Release(); }
                        }));
                    }
                    Task.WaitAll(tasks.ToArray());
                }

                bool aborted = cancel();                // يصير true عند الإلغاء أو انقطاع الهاتف
                int done = 0, okCount = 0, failCount = 0;
                long totalBytes = 0;
                var failed = new List<string>();
                var catStats = new List<(string name, int total, int ok, int fail, long bytes)>();
                var madeDirs = new HashSet<string>();   // منع تكرار إنشاء نفس المجلد (تسريع)

                var plan = new List<(Category cat, string local, string dp, string[] files)>();
                int total = 0;
                foreach (var r in roots)
                {
                    string[] files = Directory.Exists(r.local) ? Directory.GetFiles(r.local, "*", SearchOption.AllDirectories) : new string[0];
                    plan.Add((r.cat, r.local, r.dp, files)); total += files.Length;
                }
                // ملفات MTP التي فشلت قراءتها تُحتسب فاشلة (لا تختفي بصمت)
                lock (xReadFailedLock)
                    foreach (var x in xReadFailed) { total++; done++; failCount++; failed.Add("قراءة MTP  |  " + x); }

                if (!aborted && total == 0)
                {
                    if (!didContacts) Log("لا توجد ملفات للنقل.");
                    SetProgress(100); Log(""); Log("✅ انتهى.");
                    final("لا توجد ملفات للنقل", 0, "لا توجد ملفات مطابقة للنقل.");
                    return;
                }
                Log(""); Log("إجمالي الملفات: " + total);
                xTotal = total; xDone = done; PostXfer("بدء النقل…");

                // === فحص مساحة الهاتف الهدف قبل الكتابة عليه ===
                if (!aborted && d.Kind == "android")
                {
                    long needBytes = 0;
                    foreach (var r in plan) foreach (var f in r.files) { try { needBytes += new FileInfo(f).Length; } catch { } }
                    var tf = Devices.Storage(d);
                    long freeBytes = (long)(tf.free * 1024.0 * 1024.0 * 1024.0);
                    if (tf.tot > 0 && needBytes > freeBytes)
                    {
                        Log("");
                        Log("⛔ مساحة الهاتف الهدف لا تكفي للنقل:");
                        Log("   المطلوب: " + FmtSize(needBytes) + "   |   المتاح: " + FmtSize(freeBytes));
                        Log("   فرّغ مساحة على الهاتف الهدف ثم أعد المحاولة.");
                        SetCurrent("⛔ مساحة الهدف غير كافية");
                        final("⛔ مساحة الهاتف الهدف غير كافية", 0, "مساحة الهاتف الهدف لا تكفي: المطلوب " + FmtSize(needBytes) + " والمتاح " + FmtSize(freeBytes) + ".");
                        return;
                    }
                    if (tf.tot > 0) Log("✔ فحص المساحة: المطلوب " + FmtSize(needBytes) + " ضمن المتاح " + FmtSize(freeBytes) + ".");
                }

                foreach (var r in plan)
                {
                    if (aborted) break;
                    if (cancel()) { aborted = true; break; }
                    if (r.files.Length == 0) continue;
                    Log(""); Log("── " + r.cat.Name + " → الوجهة (" + r.files.Length + " ملف) ──");
                    int cok = 0, cfail = 0; long cbytes = 0;

                    // === مسار سريع (أندرويد): دفع محتوى المجلد مباشرةً للوجهة بأمر واحد ===
                    // الأمان: لا نحذف أي ملف موجود في الوجهة إطلاقاً، ولا نكتب فوقه (سياسة الأسماء أدناه).
                    bool fastDone = false;
                    if (d.Kind == "android")
                    {
                        var notes = new List<string>(); var nameFail = new List<string>();
                        int skippedN; long skippedB;
                        string[] files = AdbResolveNames(d, r.dp, r.local, r.files, out skippedN, out skippedB, notes, nameFail);
                        foreach (var n in notes) Log("  ✎ " + n);
                        if (skippedN > 0)
                        {
                            done += skippedN; okCount += skippedN; cok += skippedN; cbytes += skippedB; totalBytes += skippedB;
                            Log("  ↷ " + skippedN + " ملف موجود مسبقاً بنفس الاسم والحجم — تخطّي (بدون كتابة فوقه).");
                        }
                        foreach (var nf in nameFail) { done++; failCount++; cfail++; failed.Add(r.cat.Name + "  |  " + Path.GetFileName(nf)); }
                        if (files.Length > 0)
                        {
                            long batchBytes = 0; foreach (var f in files) { try { batchBytes += new FileInfo(f).Length; } catch { } }
                            Log("  ⚡ نقل سريع (دفعة واحدة)...");
                            string pushArgs = "-s " + d.Id + " push " + Shell.Q(r.local + Path.DirectorySeparatorChar + ".") + " " + Shell.Q(r.dp);
                            Shell.Run("adb", Shell.AdbShell(d.Id, "mkdir -p " + Shell.Sh(r.dp)));
                            var batch = Shell.RunStream("adb", pushArgs, null, cancel, CatTimeoutMs(batchBytes));
                            if (cancel()) aborted = true;
                            else if (IsDisconnect(batch.outp))
                            {
                                Log("  ⏳ انقطع الهاتف أثناء الدفعة — بانتظار عودته...");
                                if (Devices.WaitForAdb(d, 10))
                                {
                                    Log("  ✔ عاد الاتصال — إعادة المحاولة.");
                                    Shell.Run("adb", Shell.AdbShell(d.Id, "mkdir -p " + Shell.Sh(r.dp)));
                                    batch = Shell.RunStream("adb", pushArgs, null, cancel, CatTimeoutMs(batchBytes));
                                    if (cancel() || IsDisconnect(batch.outp)) aborted = true;
                                }
                                else aborted = true;
                            }
                            if (aborted)
                            {
                                // تنظيف الملف الناقص الذي قطعناه (ملفاتنا الجديدة فقط — الأسماء مضمونة غير موجودة سابقاً)
                                if (cancel()) { try { AdbVerifyAll(d, r.dp, r.local, files, true); } catch { } }
                            }
                            else
                            {
                                // === تحقق كامل: حجم كل ملف على الوجهة (ليس عيّنات) ===
                                Log("  🔎 تحقق من كل ملف بالحجم على الوجهة...");
                                var bad = AdbVerifyAll(d, r.dp, r.local, files);
                                foreach (var f in files)
                                {
                                    string rel = f.Substring(r.local.Length).TrimStart('\\', '/').Replace('\\', '/');
                                    if (bad.Contains(rel)) continue;
                                    long sz = 0; try { sz = new FileInfo(f).Length; } catch { }
                                    done++; okCount++; cok++; cbytes += sz; totalBytes += sz;
                                }
                                SetProgress((double)done / total * 100); xDone = done; xBytes = totalBytes; PostXfer("⚡ " + r.cat.Name);
                                if (bad.Count == 0)
                                {
                                    SetCurrent("⚡ " + r.cat.Name + " — " + files.Length + " ملف (تحقق كامل)");
                                    Log("  ✔ " + files.Length + " ملف — تحقق كامل بالحجم  (" + FmtSize(cbytes) + ")");
                                }
                                else
                                {
                                    // إعادة الملفات غير المؤكّدة ملف-ملف مع تحقق فردي
                                    Log("  ↩ " + bad.Count + " ملف غير مؤكّد — إعادة ملف-ملف مع تحقق...");
                                    foreach (var f in files)
                                    {
                                        if (cancel()) { aborted = true; break; }
                                        string rel = f.Substring(r.local.Length).TrimStart('\\', '/').Replace('\\', '/');
                                        if (!bad.Contains(rel)) continue;
                                        string name = Path.GetFileName(f);
                                        long sz = 0; try { sz = new FileInfo(f).Length; } catch { }
                                        done++; SetCurrent("⇄ " + name + "  (" + done + "/" + total + ")");
                                        string destRemote = r.dp + "/" + rel;
                                        int slash = destRemote.LastIndexOf('/'); string destDir = slash > 0 ? destRemote.Substring(0, slash) : r.dp;
                                        if (madeDirs.Add(destDir)) Shell.Run("adb", Shell.AdbShell(d.Id, "mkdir -p " + Shell.Sh(destDir)));
                                        var pr = Shell.RunStream("adb", "-s " + d.Id + " push " + Shell.Q(f) + " " + Shell.Q(destRemote), null, cancel, FileTimeoutMs(sz));
                                        bool vok = false;
                                        if (pr.ok)
                                        {
                                            var stt = Shell.Run("adb", Shell.AdbShell(d.Id, "stat -c %s " + Shell.Sh(destRemote)), 30000);
                                            long rsz = 0; long.TryParse((stt.outp ?? "").Trim(), out rsz);
                                            vok = (rsz == sz && sz > 0) || (sz == 0 && stt.ok);
                                        }
                                        if (vok) { okCount++; cok++; cbytes += sz; totalBytes += sz; Log("  [" + done + "/" + total + "]  ✔ " + name + "  (" + FmtSize(sz) + ")"); }
                                        else
                                        {
                                            failCount++; cfail++; failed.Add(r.cat.Name + "  |  " + name);
                                            Log("  [" + done + "/" + total + "]  ✗ فشل/لم يتحقق: " + name); LogError("نقل/" + r.cat.Name, name + " | " + Trim(pr.outp));
                                            // حذف النسخة الناقصة (ملفنا الجديد فقط)
                                            Shell.Run("adb", Shell.AdbShell(d.Id, "rm -f " + Shell.Sh(destRemote)), 30000);
                                        }
                                        SetProgress((double)done / total * 100); xDone = done; xBytes = totalBytes; PostXfer("⇄ " + name);
                                        if (cancel()) { aborted = true; break; }
                                        if (!pr.ok && IsDisconnect(pr.outp)) { aborted = true; break; }
                                    }
                                }
                            }
                        }
                        fastDone = true;
                    }

                    // === مسار MTP: كتابة القسم كاملاً عبر Shell32 (نسخ + تحقق بالحجم لكل ملف) ===
                    if (!fastDone && !aborted && d.Kind == "mtp")
                    {
                        Log("  📟 نقل عبر MTP (نسخ + تحقق بالحجم)...");
                        bool mtpCancelled = MtpWriteCategory(d, r.dp, r.local, r.files,
                            (name, okf, bytes) =>
                            {
                                done++;
                                if (okf) { okCount++; cok++; cbytes += bytes; totalBytes += bytes; Log("  [" + done + "/" + total + "]  ✔ " + name + "  (" + FmtSize(bytes) + ")"); }
                                else { failCount++; cfail++; failed.Add(r.cat.Name + "  |  " + name); Log("  [" + done + "/" + total + "]  ✗ فشل/لم يكتمل: " + name); LogError("MTP/" + r.cat.Name, name); }
                                SetProgress((double)done / total * 100); xDone = done; xBytes = totalBytes; SetCurrent("⇄ " + name); PostXfer("⇄ " + name);
                            },
                            cancel);
                        if (mtpCancelled || cancel()) aborted = true;
                        fastDone = true;   // تم التعامل مع القسم عبر MTP — لا نكرّر بالمسار ملف-ملف
                    }

                    // === المسار ملف ملف (آيفون) ===
                    if (!fastDone && !aborted)
                    {
                        foreach (var f in r.files)
                        {
                            string rel = f.Substring(r.local.Length).TrimStart('\\', '/').Replace('\\', '/');
                            string name = Path.GetFileName(f);
                            long sz = 0; try { sz = new FileInfo(f).Length; } catch { }
                            done++;
                            SetCurrent("⇄ " + name + "   (" + done + "/" + total + ")");
                            bool ok; string err = "";
                            try
                            {
                                var pr = Shell.RunStream("pymobiledevice3", "afc push " + Shell.Q(f) + " " + Shell.Q(r.dp + "/" + rel) + " --udid " + d.Id, null, cancel, FileTimeoutMs(sz));
                                ok = pr.ok; err = pr.outp;
                            }
                            catch (Exception ex) { ok = false; err = ex.Message; }

                            if (ok) { okCount++; cok++; cbytes += sz; totalBytes += sz; Log("  [" + done + "/" + total + "]  ✔ " + name + "  (" + FmtSize(sz) + ")"); }
                            else { failCount++; cfail++; failed.Add(r.cat.Name + "  |  " + name); Log("  [" + done + "/" + total + "]  ✗ فشل: " + name); LogError("نقل/" + r.cat.Name, name + " | " + Trim(err)); }
                            SetProgress((double)done / total * 100);
                            xDone = done; xBytes = totalBytes; PostXfer("⇄ " + name);

                            // كشف انقطاع الهاتف أو إلغاء المستخدم — نوقف بأمان
                            if (!ok && IsDisconnect(err)) { aborted = true; break; }
                            if (cancel()) { aborted = true; break; }
                        }
                    }
                    catStats.Add((r.cat.Name, r.files.Length, cok, cfail, cbytes));
                }

                if (aborted)
                {
                    bool byUser = cancel();
                    string why = byUser ? "أُلغي النقل بواسطة المستخدم" : "توقّف النقل: انقطع اتصال الهاتف";
                    SetCurrent(byUser ? "⏹ أُلغي النقل" : "⛔ انقطع الاتصال بالهاتف");
                    Log(""); Log((byUser ? "⏹ " : "⛔ ") + why + ".");
                    Log("الملفات المنقولة قبل التوقّف تبقى على الجهاز؛ أعد النقل لإكمال الباقي (الموجود يُتخطّى تلقائياً).");
                    LogOp(why + " (" + okCount + " ملف)");
                    // تقرير نهائي حتى عند الإلغاء/الانقطاع
                    double asecs = (DateTime.Now - t0).TotalSeconds;
                    failed.Insert(0, "⚠ " + why + " — العملية لم تكتمل");
                    string arep = SaveReportDetailed(s, d, total, okCount, failCount, totalBytes, asecs, catStats, failed);
                    xLastReport = arep;
                    xDone = okCount; xBytes = totalBytes;
                    PostXfer(byUser ? "⏹ أُلغي النقل" : "⛔ انقطع الاتصال");
                    final(byUser ? "⏹ أُلغي النقل" : "⛔ انقطع الاتصال", okCount, why);
                    return;
                }

                SetProgress(100); SetCurrent("✅ اكتمل النقل");
                double secs = (DateTime.Now - t0).TotalSeconds;
                Log(""); Log("═══════ التقرير المفصّل ═══════");
                foreach (var cs in catStats) Log("• " + cs.name + ": " + cs.ok + "/" + cs.total + " ملف  (" + FmtSize(cs.bytes) + ")" + (cs.fail > 0 ? "  فشل " + cs.fail : ""));
                Log("────────────────────────");
                Log("الإجمالي: " + total + " ملف  |  نجح: " + okCount + "  |  فشل: " + failCount);
                Log("الحجم الكلي: " + FmtSize(totalBytes) + "  |  المدة: " + (int)secs + " ثانية" + (secs > 0 ? "  |  السرعة: " + FmtSize((long)(totalBytes / secs)) + "/ث" : ""));
                if (failCount > 0) { Log("الفاشلة:"); foreach (var x in failed) Log("   ✗ " + x); }
                string repPath = SaveReportDetailed(s, d, total, okCount, failCount, totalBytes, secs, catStats, failed);
                xLastReport = repPath;
                Log("✅ انتهى — التقرير المفصّل انفتح تلقائياً.");
                LogOp(string.Format("تم نقل {0} ملف بنجاح ({1})", okCount, FmtSize(totalBytes)));
                xDone = okCount; xBytes = totalBytes; PostXfer("✅ اكتمل النقل");
                final("✅ اكتمل النقل", okCount, "اكتمل النقل: نجح " + okCount + "، فشل " + failCount);
                if (repPath != null) { try { System.Diagnostics.Process.Start(new ProcessStartInfo(repPath) { UseShellExecute = true }); } catch { } }
            }
            catch (Exception ex)
            {
                // 13.9.1: لا نبتلع الأخطاء بصمت — نسجّلها ونبلّغ الواجهة
                try { LogError("نقل/خطأ غير متوقّع", ex.Message + " | " + ex.StackTrace); } catch { }
                try { Log("⛔ خطأ غير متوقّع أثناء النقل: " + ex.Message); SetCurrent("⛔ توقّف النقل بسبب خطأ"); } catch { }
                final("⛔ توقّف النقل بسبب خطأ", 0, "توقّف النقل بسبب خطأ غير متوقّع: " + ex.Message + " — التفاصيل في errors.log");
            }
            finally
            {
                if (!finalPosted) { try { final(cancel() ? "⏹ أُلغي النقل" : "⚠ توقّف النقل", 0, ""); } catch { } }
                try { Directory.Delete(tmp, true); } catch { }
                // القفل يتحرّر فقط هنا — بعد انتهاء العملية فعلاً
                if (ReferenceEquals(xferCts, cts)) xferCts = null;
                xferRunning = false;
                EndOp();
                try
                {
                    if (btnStart.InvokeRequired) btnStart.BeginInvoke(new Action(() => { btnStart.Enabled = true; btnStart.Text = "▶  ابدأ النقل"; }));
                    else { btnStart.Enabled = true; btnStart.Text = "▶  ابدأ النقل"; }
                }
                catch { }
            }
        }

        // تحقق كامل: يقارن حجم كل ملف على الوجهة (ADB) بالحجم المحلي — يرجع المسارات غير المطابقة/المفقودة
        // removePartial=true: يحذف من الوجهة الملفات الموجودة بحجم غير مطابق (نسخ ناقصة كتبناها نحن بعد الإلغاء)
        HashSet<string> AdbVerifyAll(Device d, string destBase, string localBase, string[] files, bool removePartial = false)
        {
            var bad = new HashSet<string>();
            var want = new Dictionary<string, long>();          // remotePath -> localSize
            var relByRemote = new Dictionary<string, string>(); // remotePath -> relPath
            foreach (var f in files)
            {
                string rel = f.Substring(localBase.Length).TrimStart('\\', '/').Replace('\\', '/');
                string remote = destBase + "/" + rel;
                long lsz = 0; try { lsz = new FileInfo(f).Length; } catch { }
                want[remote] = lsz; relByRemote[remote] = rel;
            }
            var got = new Dictionary<string, long>();            // remotePath -> deviceSize
            var keys = new List<string>(want.Keys);
            for (int i = 0; i < keys.Count; i += 100)
            {
                if (!removePartial && xferCancel) break;
                var chunk = keys.GetRange(i, Math.Min(100, keys.Count - i));
                // صيغة "الحجم|المسار" لكل ملف؛ كل مسار مُقتبس لشِل الجهاز (13.9.1) والأمر يصل لـ adb كوسيط واحد
                string args = Shell.AdbShell(d.Id, "stat -c '%s|%n' " + string.Join(" ", chunk.Select(Shell.Sh)));
                var rr = Shell.Run("adb", args, 120000);
                if (IsDisconnect(rr.outp)) break;
                foreach (var ln in (rr.outp ?? "").Replace("\r", "").Split('\n'))
                {
                    int bar = ln.IndexOf('|'); if (bar <= 0) continue;
                    long sz; if (long.TryParse(ln.Substring(0, bar).Trim(), out sz)) got[ln.Substring(bar + 1)] = sz;
                }
            }
            var partial = new List<string>();
            foreach (var kv in want)
            {
                long g; bool has = got.TryGetValue(kv.Key, out g);
                if (!has || g != kv.Value) { bad.Add(relByRemote[kv.Key]); if (has) partial.Add(kv.Key); }
            }
            if (removePartial)
                for (int i = 0; i < partial.Count; i += 50)
                {
                    var chunk = partial.GetRange(i, Math.Min(50, partial.Count - i));
                    Shell.Run("adb", Shell.AdbShell(d.Id, "rm -f " + string.Join(" ", chunk.Select(Shell.Sh))), 60000);
                }
            return bad;
        }

        // كشف انقطاع الهاتف من مخرجات adb
        // 13.9.1: «closed» وحدها كانت توقف النقل لأي مخرجات عادية فيها الكلمة — صارت مطابقة لرسائل adb الفعلية فقط
        static bool IsDisconnect(string outp)
        {
            if (string.IsNullOrEmpty(outp)) return false;
            string o = outp.ToLower();
            return o.Contains("device not found") || o.Contains("no devices") || o.Contains("device offline")
                || o.Contains("not found") && o.Contains("device") || o.Contains("protocol fault")
                || o.Contains("connection reset") || o.Contains("device still authorizing")
                || Regex.IsMatch(o, @"(^|\n)\s*(adb: )?error: closed\s*($|\n)") || o.Contains("connection closed");
        }

        // 13.9.1: قراءة قابلة للإلغاء (تقتل عملية adb/pymobiledevice3 فوراً)، مهلة تتناسب مع الحجم، و«pull -a» يحافظ على تاريخ الملفات
        (bool ok, string outp) ReadFolder(Device dev, string remote, string local, long bytes, Func<bool> cancel)
        {
            if (dev.Kind == "android") return Shell.RunStream("adb", "-s " + dev.Id + " pull -a " + Shell.Q(remote) + " " + Shell.Q(local), null, cancel, CatTimeoutMs(bytes));
            if (dev.Kind == "mtp") return ReadFolderMtp(dev, remote, local);
            Directory.CreateDirectory(local);
            return Shell.RunStream("pymobiledevice3", "afc pull " + Shell.Q(remote) + " " + Shell.Q(local) + " --udid " + dev.Id, null, cancel, CatTimeoutMs(bytes));
        }

        static string Trim(string s) { s = (s ?? "").Trim(); return s.Length > 140 ? s.Substring(0, 140) : s; }
    }
}
