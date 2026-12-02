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

        // إيجاد عنصر جهاز MTP ضمن «هذا الكمبيوتر»
        // 13.10 (M7): المطابقة بمسار عنصر الشِل الثابت (معرّف PnP/USB) — هاتفين بنفس الاسم ما يختلطون.
        // احتياط: بالاسم فقط إذا ماكو غير جهاز واحد بهذا الاسم (وإلا null بدل ما نكتب على الجهاز الغلط).
        dynamic MtpDeviceItem(dynamic sh, Device dev)
        {
            string wantPath = MtpPathFromId(dev.Id);
            string wantName = dev.RawName ?? dev.Model;
            dynamic pc = sh.NameSpace(17);
            dynamic byName = null; int nameHits = 0;
            foreach (dynamic it in pc.Items())
            {
                bool isF = false; string path = "", nm = "";
                try { isF = it.IsFolder; path = (string)it.Path; nm = (string)it.Name; } catch { }
                if (!isF || path == null || !path.StartsWith("::")) continue;
                if (wantPath != null && string.Equals(path, wantPath, StringComparison.OrdinalIgnoreCase)) return it;
                if (nm == wantName) { nameHits++; byName = it; }
            }
            return nameHits == 1 ? byName : null;
        }

        // "mtp:<مسار الشِل>" → المسار (null إذا المعرّف قديم بصيغة "mtp:<الاسم>")
        static string MtpPathFromId(string id)
        {
            if (string.IsNullOrEmpty(id) || !id.StartsWith("mtp:")) return null;
            string p = id.Substring(4);
            return p.StartsWith("::") ? p : null;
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
                        dynamic devItem = MtpDeviceItem(sh, dev);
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
                        dynamic devItem = MtpDeviceItem(sh, dev);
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
            if (Devices.Unauthorized > 0) Log("⚠ " + Devices.Unauthorized + " جهاز غير مصرّح — " + VendorHint("state:unauthorized"));
            if (Devices.Offline > 0) Log("⚠ " + Devices.Offline + " جهاز غير متصل (offline) — " + VendorHint("state:offline"));
            if ((Devices.Unauthorized > 0 || Devices.Offline > 0) && nm > 0) Log("↪ بديل بدون ADB: اختار جهاز 📟 MTP من القائمة (وسائط وملفات).");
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
            if (s.Id == d.Id) { MessageBox.Show("لازم جهازين مختلفين."); return; }   // 13.10: مقارنة بالمعرّف مو بالرقم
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

        // 13.10 (M9): الاستعلام يمرّ كوسيط واحد لـ adb (Shell.AdbShell) وشرط --where مقتبس لشِل الهاتف (Shell.Sh)،
        // فعلامات ' حول mimetype توصل لـ content سليمة. يرجع ملاحظة عربية قصيرة للمستخدم (تظهر بنهاية النقل).
        string HandleContacts(Device s, Device d)
        {
            Log("── جهات الاتصال / الأسماء ──");
            if (s.Kind == "mtp") { Log("  جهات الاتصال تحتاج ADB (فعّل «تصحيح USB»). غير متاحة عبر MTP."); return "جهات الاتصال ما انتقلت: تحتاج «تصحيح USB» (ADB)، ما تشتغل عبر MTP."; }
            if (s.Kind != "android") { Log("  قراءة الأسماء من الآيفون غير مدعومة. شاركها كملف vcf عبر AirDrop."); return "جهات الاتصال ما انتقلت: قراءة الأسماء من الآيفون غير مدعومة — استخدم iCloud أو شاركها كملف vcf."; }
            string exports = ExportsDir;
            string vcf = Path.Combine(exports, "CenterPoint_Contacts.vcf");
            Log("  قراءة الأسماء من المصدر...");
            var r = Shell.Run("adb", Shell.AdbShell(s.Id, ContactsQueryCmd()));
            if (!r.ok) { Log("  فشل: " + Trim(r.outp)); LogError("جهات الاتصال", Trim(r.outp)); return "جهات الاتصال ما انتقلت: تعذّرت قراءتها من الهاتف المصدر (التفاصيل بـ errors.log)."; }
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
            if (people.Count == 0) { Log("  لم يتم العثور على أسماء."); return "جهات الاتصال: ما لگينا أسماء بالهاتف المصدر (ممكن محفوظة بحساب Google فقط)."; }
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
                string remote = MapStoragePath("/sdcard/Download/CenterPoint_Contacts.vcf", AndroidStorageRoot(d));
                var p1 = Shell.Run("adb", "-s " + d.Id + " push " + Shell.Q(vcf) + " " + remote);
                if (!p1.ok) { Log("  فشل الإرسال: " + Trim(p1.outp)); return "جهات الاتصال: انصدّرت " + people.Count + " اسم بس فشل إرسالها للهاتف الهدف — الملف بمجلد exports."; }
                Shell.Run("adb", Shell.AdbShell(d.Id, "am start -a android.intent.action.VIEW -d " + Shell.Sh("file://" + remote) + " -t text/x-vcard"));
                Log("  ✔ افتح شاشة جهاز الوجهة واضغط (استيراد/موافق).");
                return "جهات الاتصال: " + people.Count + " اسم بملف Download/CenterPoint_Contacts.vcf بالهاتف الهدف — افتح الهاتف واضغط «استيراد». إذا ما انفتحت الشاشة، افتح الملف من تطبيق الملفات.";
            }
            Log("  الوجهة آيفون: أرسل ملف exports بـ AirDrop وافتحه ليستورد.");
            return "جهات الاتصال: " + people.Count + " اسم محفوظة بملف exports\\CenterPoint_Contacts.vcf — أرسله للآيفون بـ AirDrop وافتحه حتى ينضاف.";
        }

        // أمر قراءة الأسماء (نص أمر شِل الهاتف؛ يُمرَّر كاملاً عبر Shell.AdbShell)
        static string ContactsQueryCmd()
        {
            return "content query --uri content://com.android.contacts/data --where " + Shell.Sh("mimetype='vnd.android.cursor.item/phone_v2'") + " --projection display_name:data1";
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
                                  List<(string name, int total, int ok, int fail, long bytes)> cats, List<string> failed, List<string> notes = null)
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
                sb.AppendLine(dEng == "ios"
                    ? "التحقق:       تأكّدنا إن كل ملف موجود على الآيفون (AFC ما يعطي الحجم، فما انفحص الحجم)."
                    : "التحقق:       تمّ فحص حجم كل ملف على الوجهة (ليس عيّنات).");
                if (notes != null && notes.Count > 0)
                {
                    sb.AppendLine("----------------------------------------");
                    sb.AppendLine("ملاحظات:");
                    foreach (var n in notes) sb.AppendLine("   • " + n);
                }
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
            if (!AdbHasStatC(d))
            {
                // 13.10: أجهزة قديمة بدون «stat -c»/find (toolbox أندرويد 5): «ls -lR» وتحليل الحجم
                var rl = Shell.Run("adb", Shell.AdbShell(d.Id, "ls -lR " + Shell.Sh(dir)), 300000);
                string ol = rl.outp ?? "";
                if (!rl.ok && !ol.Contains("No such file")) return null;
                foreach (var kv in ParseLsRecursive(ol, dir)) map[kv.Key] = kv.Value;
                return map;
            }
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

        // ======== 13.10: فحص الوسائط بعد الدفع لأندرويد (حتى تبين الصور بالمعرض بدون إعادة تشغيل) ========
        // file:// URI مع ترميز النسبة المئوية لكل بايت UTF-8 غير آمن (المسافة، #، ?، %، العربي...)
        // getPath() بأندرويد يفك الترميز فيرجع المسار الأصلي بالضبط.
        static string AndroidFileUri(string path)
        {
            var sb = new StringBuilder("file://");
            foreach (byte b in Encoding.UTF8.GetBytes(path ?? ""))
            {
                char c = (char)b;
                bool safe = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                            || c == '-' || c == '_' || c == '.' || c == '~' || c == '/';
                if (safe) sb.Append(c); else sb.Append('%').Append(((int)b).ToString("X2"));
            }
            return sb.ToString();
        }

        // أوامر البث مجمّعة بأوامر shell قليلة (كل مسار مقتبس لشِل الجهاز)
        static List<string> MediaScanCommands(IEnumerable<string> paths, int perCmd)
        {
            var cmds = new List<string>();
            var cur = new List<string>();
            foreach (var p in paths)
            {
                cur.Add("am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d " + Shell.Sh(AndroidFileUri(p)) + " >/dev/null 2>&1");
                if (cur.Count >= perCmd) { cmds.Add(string.Join("; ", cur) + "; echo CP_SCAN_OK"); cur.Clear(); }
            }
            if (cur.Count > 0) cmds.Add(string.Join("; ", cur) + "; echo CP_SCAN_OK");
            return cmds;
        }

        // يطلب من الهاتف فهرسة الملفات الجديدة. أندرويد 10+ (SDK 29+): بث لكل مجلد يكفي (الفاحص الحديث يفحص المجلد كله).
        // أندرويد 9 وأقدم: بث لكل ملف (حد أقصى 3000 ملف؛ الباقي يظهر بعد إعادة التشغيل). احتياط أندرويد 10+: content call scan_volume.
        // أي فشل هنا ما يأثر على النقل — الملفات منقولة ومتحقق منها؛ بس يتسجّل ونبلّغ المستخدم.
        string AdbMediaScan(Device d, List<string> remoteFiles, Func<bool> cancel)
        {
            if (remoteFiles == null || remoteFiles.Count == 0) return null;
            int sdk = 0; try { int.TryParse((Devices.Prop(d, "ro.build.version.sdk") ?? "").Trim(), out sdk); } catch { }
            List<string> targets;
            bool perFile = sdk > 0 && sdk < 29;
            int left = 0;
            if (perFile)
            {
                targets = remoteFiles.Take(3000).ToList();
                left = Math.Max(0, remoteFiles.Count - targets.Count);
            }
            else
            {
                targets = remoteFiles.Select(f => { int i = f.LastIndexOf('/'); return i > 0 ? f.Substring(0, i) : f; })
                                     .Distinct(StringComparer.Ordinal).Take(400).ToList();
            }
            int okCmds = 0, allCmds = 0;
            foreach (var cmd in MediaScanCommands(targets, 40))
            {
                if (cancel != null && cancel()) break;
                allCmds++;
                var r = Shell.Run("adb", Shell.AdbShell(d.Id, cmd), 120000);
                if ((r.outp ?? "").Contains("CP_SCAN_OK")) okCmds++;
            }
            bool fallback = false;
            if (!perFile && okCmds < allCmds)
            {
                var r2 = Shell.Run("adb", Shell.AdbShell(d.Id, "content call --uri content://media --method scan_volume --arg external_primary"), 120000);
                fallback = r2.ok && !(r2.outp ?? "").ToLower().Contains("exception");
            }
            if (allCmds > 0 && (okCmds == allCmds || fallback))
                return left > 0 ? "تم طلب فهرسة " + targets.Count + " ملف بالمعرض؛ " + left + " ملف ثاني يبين بعد إعادة تشغيل الهاتف." : null;
            LogError("فحص الوسائط", "sdk=" + sdk + " ok=" + okCmds + "/" + allCmds);
            return "إذا بعض الصور ما بانت بالمعرض، أعد تشغيل الهاتف الهدف (الملفات موجودة بمكانها).";
        }

        // ======== 13.10: وجهة آيفون — نفس سياسة الأسماء وتنظيف الملف الناقص مثل أندرويد ========
        // قائمة المسارات الموجودة تحت مجلد على الآيفون (afc ls -r). مجلد غير موجود = قائمة فارغة؛ null = تعذّرت القراءة.
        static HashSet<string> IosRemoteList(Device d, string dir)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // نظام ملفات الآيفون لا يميّز حالة الأحرف عادةً
            var r = Shell.Run("pymobiledevice3", "afc ls -r " + Shell.Q(dir) + " --udid " + d.Id, 300000);
            string o = r.outp ?? "";
            if (!r.ok)
            {
                if (o.Contains("AfcFileNotFoundError") || o.Contains("ObjectNotFound") || o.Contains("No such file")) return set;
                return null;
            }
            foreach (var ln in o.Replace("\r", "").Split('\n'))
            {
                string t = ln.Trim();
                if (t.Length == 0) continue;
                if (!t.StartsWith("/")) t = "/" + t;
                set.Add(t.TrimEnd('/'));
            }
            return set;
        }

        // أي اسم موجود مسبقاً على الآيفون → "name (1).ext" (AFC ما يعطي حجم الملف، فما نكدر نتخطّى بأمان؛ ما نكتب فوق شي أبداً)
        string[] IosResolveNames(HashSet<string> existing, string destBase, string localBase, string[] files, List<string> notes, List<string> failedOut)
        {
            var taken = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var f in files)
            {
                string rel = f.Substring(localBase.Length).TrimStart('\\', '/').Replace('\\', '/');
                string remote = destBase.TrimEnd('/') + "/" + rel;
                if (!taken.Contains(remote)) { taken.Add(remote); result.Add(f); continue; }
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
                catch { failedOut.Add(f); }   // لا ندفعه باسمه الأصلي أبداً
            }
            return result.ToArray();
        }

        // afc push ما ينشئ المجلد الأب لملف مفرد، فننشئ شجرة المجلدات (فارغة) مرة وحدة لكل قسم بدفع نسخة فارغة منها
        void IosEnsureDirs(Device d, string destBase, string localBase, string scratch)
        {
            string db = destBase.TrimEnd('/');
            int sl = db.LastIndexOf('/');
            string leaf = sl >= 0 ? db.Substring(sl + 1) : db;
            string parent = sl > 0 ? db.Substring(0, sl) : "/";
            if (string.IsNullOrEmpty(leaf)) return;
            string mirror = Path.Combine(scratch, "_iosdirs_" + Guid.NewGuid().ToString("N").Substring(0, 6), SafeName(leaf));
            try
            {
                Directory.CreateDirectory(mirror);
                foreach (var dir in Directory.GetDirectories(localBase, "*", SearchOption.AllDirectories))
                    Directory.CreateDirectory(Path.Combine(mirror, dir.Substring(localBase.Length).TrimStart('\\', '/')));
                var r = Shell.Run("pymobiledevice3", "afc push " + Shell.Q(mirror) + " " + Shell.Q(parent) + " --udid " + d.Id, 300000);
                if (!r.ok) LogError("آيفون/مجلدات", Trim(r.outp));
            }
            catch (Exception ex) { LogError("آيفون/مجلدات", ex.Message); }
            finally { try { Directory.Delete(Path.GetDirectoryName(mirror), true); } catch { } }
        }

        // 13.10: رسالة صريحة بعد النقل لآيفون. ما في طريقة رسمية (لا pymobiledevice3 ولا غيرها) تضيف صور لمكتبة «الصور»
        // عبر AFC — الملفات تنحفظ بذاكرة الوسائط (DCIM) بس تطبيق الصور ما يقراها، وتطبيق «الملفات» ما يشوف هذا المكان.
        static string IosPhotosNote(string pcCopy)
        {
            string s = "تنبيه آيفون: الملفات انكتبت بذاكرة الآيفون بمجلد DCIM، بس آبل ما تسمح لأي برنامج كمبيوتر يضيفها لتطبيق «الصور»، "
                     + "فغالباً ما راح تبين بتطبيق الصور ولا بتطبيق «الملفات». ";
            if (!string.IsNullOrEmpty(pcCopy))
                s += "نسخة منها محفوظة بالكمبيوتر بمجلد: " + pcCopy + " . ";
            s += "حتى تبين بالصور: استخدم iCloud للصور، أو AirDrop، أو برنامج Apple Devices / iTunes ← الصور ← «مزامنة الصور» من هذا المجلد.";
            return s;
        }

        void Transfer(Device s, Device d, List<string> sel, System.Threading.CancellationTokenSource cts)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "cp_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<bool> cancel = () => cts.IsCancellationRequested;
            // 13.9.1: كل مسار خروج يرسل حالة نهائية لواجهة الويب (حتى لا تبقى معلّقة على «بدء النقل…»)
            bool finalPosted = false;
            bool finishedOk = false;   // 13.10: 100% بس إذا انتهت العملية فعلاً؛ الإلغاء/الخطأ يرسل النسبة الحقيقية
            Action<string, int, string> final = (st, dn, tt) =>
            {
                finalPosted = true;
                int fpct = finishedOk ? 100 : ProgressPct(xTotalBytes, xDoneBytes, xTotal, xDone);
                PostWeb(JsonSerializer.Serialize(new { type = "xdone", status = st, done = dn, ok = xOk, fail = xFail, total = xTotal, pct = fpct, complete = finishedOk, toast = tt }));
            };
            lock (xReadFailedLock) xReadFailed.Clear();
            try
            {
                Directory.CreateDirectory(tmp);
                var t0 = DateTime.Now;
                xStart = t0; xTotal = 0; xDone = 0; xBytes = 0; xOk = 0; xFail = 0; xTotalBytes = 0; xDoneBytes = 0;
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
                    // 13.10: مطابقة السطر كاملاً (السيريال ABC ما يطابق XABC)
                    bool srcOk = sEng != "adb" || Regex.IsMatch(adl.outp ?? "", @"(?m)^" + Regex.Escape(s.Id) + @"\s+device\b");
                    bool dstOk = dEng != "adb" || Regex.IsMatch(adl.outp ?? "", @"(?m)^" + Regex.Escape(d.Id) + @"\s+device\b");
                    // انقطاع لحظي؟ ننتظر عودة الجهاز بضع ثوانٍ قبل التوقّف
                    if (!srcOk && sEng == "adb") { Log("   ⏳ المصدر غير ظاهر — بانتظار عودته..."); srcOk = Devices.WaitForAdb(s, 8); }
                    if (!dstOk && dEng == "adb") { Log("   ⏳ الوجهة غير ظاهرة — بانتظار عودتها..."); dstOk = Devices.WaitForAdb(d, 8); }
                    if (!srcOk || !dstOk)
                    {
                        if (!srcOk) Log("   ⚠ المصدر غير متاح عبر ADB — فعّل «تصحيح USB» والسماح، أو اختر الجهاز بوضع 📟 MTP.");
                        if (!dstOk) Log("   ⚠ الوجهة غير متاحة عبر ADB — فعّل «تصحيح USB» والسماح، أو اختر الجهاز بوضع 📟 MTP.");
                        SetCurrent("⚠ جهاز ADB غير متصل");
                        LogError("المحرّك الموحّد", "ADB غير متاح: src=" + srcOk + " dst=" + dstOk);
                        // 13.10: إرشاد حسب الحالة (غير مصرّح/offline) + اقتراح جهاز MTP إذا ظاهر
                        string adbHint = null;
                        foreach (var dv in new[] { srcOk ? null : s, dstOk ? null : d })
                        {
                            if (dv == null) continue;
                            var stm = Regex.Match(adl.outp ?? "", @"(?m)^" + Regex.Escape(dv.Id) + @"\s+(\S+)");
                            string h = stm.Success ? VendorHint("state:" + stm.Groups[1].Value) : null;
                            if (h == null) h = VendorHint("state:unauthorized");
                            if (adbHint == null) adbHint = h;
                        }
                        if (adbHint != null) Log("   ℹ " + adbHint);
                        var mtpAlt = devices.ToList().FirstOrDefault(x => x.Kind == "mtp");
                        string mtpTip = mtpAlt != null ? " أو اختار «📟 " + mtpAlt.Model + "» (MTP) بدله." : " أو اختار بالهاتف «نقل الملفات» وانقل بوضع 📟 MTP.";
                        Log("   ↪ بديل بدون ADB:" + mtpTip);
                        final("⚠ جهاز ADB غير متصل", 0, (adbHint ?? "جهاز ADB غير متصل. فعّل تصحيح USB.") + mtpTip);
                        return;
                    }
                    Log("   ✔ ADB: نقل كامل وسريع متاح.");
                }
                // 13.10: الآيفون — فحص الوثوق/التعريفات قبل البدء (lockdown فقط؛ ما نستخدم خدمات المطوّر، فيشتغل iOS 12–18 بدون نفق)
                foreach (var iv in new[] { s, d })
                {
                    if (iv.Kind != "ios") continue;
                    var ii = IosInfo(iv, true);
                    if (!ii.ok)
                    {
                        Log("   ⚠ " + ii.hint);
                        SetCurrent("⚠ الآيفون غير جاهز");
                        LogError("آيفون", ii.hint);
                        final("⚠ الآيفون غير جاهز", 0, ii.hint);
                        return;
                    }
                }
                // 13.10: وصف الأجهزة للمستخدم (الموديل + الإصدار + الطريقة) وملاحظات الشركة
                try { Log("   📱 المصدر: " + DeviceInfoLine(s)); Log("   📱 الوجهة: " + DeviceInfoLine(d)); } catch { }
                string vendorNote = null;
                try { vendorNote = VendorHintFor(d) ?? VendorHintFor(s); if (vendorNote != null) Log("   ℹ " + vendorNote); } catch { }
                // 13.10: مسار التخزين الفعلي لكل جهاز ADB (/sdcard أو /storage/emulated/0 أو $EXTERNAL_STORAGE)
                Func<Device, Category, string> pathFor = (dev, cat) =>
                    dev.Kind == "ios" ? cat.Ios : (dev.Kind == "android" && cat.Android != null ? MapStoragePath(cat.Android, AndroidStorageRoot(dev)) : cat.Android);
                if (sEng == "mtp" || dEng == "mtp")
                    Log("   ℹ MTP: وسائط وملفات فقط (جهات الاتصال تحتاج ADB). التحقق بالحجم مُفعّل.");

                bool didContacts = false;
                string contactsNote = null;
                if (sel.Contains(CONTACTS)) { sel.Remove(CONTACTS); contactsNote = HandleContacts(s, d); didContacts = true; }

                var jobs = new List<Category>();
                foreach (var name in sel)
                {
                    var c = cats.FirstOrDefault(x => x.Name == name);
                    if (c == null) continue;
                    // MTP وأندرويد يستخدمان مسار /sdcard نفسه؛ الآيفون يستخدم مسار Apple
                    string sp = pathFor(s, c);
                    string dp = pathFor(d, c);
                    if (sp == null || dp == null) { Log("── " + name + " ── غير مدعوم، تخطّي."); continue; }
                    // 13.10: أندرويد 11+ يمنع adb من Android/data و Android/obb (التخزين المحصور)
                    if ((s.Kind == "android" && IsScopedBlocked(sp, AndroidSdk(s))) || (d.Kind == "android" && IsScopedBlocked(dp, AndroidSdk(d))))
                    { Log("── " + name + " ── تخطّي: أندرويد 11 وأحدث يمنع الوصول لمجلد Android/data عبر الكيبل (حماية من النظام)."); continue; }
                    jobs.Add(c);
                }
                if (jobs.Count == 0)
                {
                    if (!didContacts) Log("لا يوجد قسم قابل للنقل.");
                    SetProgress(100); Log(""); Log("✅ انتهى.");
                    finishedOk = true;
                    final(didContacts ? "انتهى (جهات الاتصال)" : "لا يوجد قسم قابل للنقل", 0,
                          didContacts ? (contactsNote ?? "جهات الاتصال: راجع السجل.") : "لا يوجد قسم قابل للنقل بين هذين الجهازين.");
                    return;
                }

                // === 13.9.1: فحص مساحة الكمبيوتر (مجلد التجهيز المؤقت) قبل القراءة ===
                var srcSizes = new Dictionary<string, long>();
                if (s.Kind == "android")
                {
                    long srcBytes = 0;
                    foreach (var c in jobs) { long b = AdbDirBytes(s, pathFor(s, c)); srcSizes[c.Name] = b; if (b > 0) srcBytes += b; }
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
                                string sp = pathFor(s, cc);
                                string dp = pathFor(d, cc);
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
                                if (!rd.ok)
                                {
                                    Log("  فشل القراءة " + cc.Name + ": " + Trim(rd.outp)); LogError("قراءة/" + cc.Name, Trim(rd.outp));
                                    string rh = s.Kind == "ios" ? IosHint(rd.outp) : null; if (rh != null) Log("  ℹ " + rh);
                                    return;
                                }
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
                long totalBytes = 0;                    // حجم الملفات الناجحة
                long doneBytes = 0;                     // 13.10: حجم كل الملفات المعالَجة (نجاح/فشل/تخطّي) — للنسبة والوقت المتبقّي
                var endNotes = new List<string>();      // 13.10: ملاحظات تظهر للمستخدم بنهاية النقل وبالتقرير
                if (contactsNote != null) endNotes.Add(contactsNote);
                Action sync = () =>
                {
                    xDone = done; xOk = okCount; xFail = failCount; xBytes = totalBytes;
                    System.Threading.Interlocked.Exchange(ref xDoneBytes, doneBytes);
                };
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
                    finishedOk = true;
                    final("لا توجد ملفات للنقل", 0, "لا توجد ملفات مطابقة للنقل.");
                    return;
                }
                long planBytes = 0;
                foreach (var r in plan) foreach (var f in r.files) { try { planBytes += new FileInfo(f).Length; } catch { } }
                Log(""); Log("إجمالي الملفات: " + total + "  (" + FmtSize(planBytes) + ")");
                xTotal = total; xTotalBytes = planBytes; sync(); PostXfer("بدء النقل…");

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
                            done += skippedN; okCount += skippedN; cok += skippedN; cbytes += skippedB; totalBytes += skippedB; doneBytes += skippedB;
                            Log("  ↷ " + skippedN + " ملف موجود مسبقاً بنفس الاسم والحجم — تخطّي (بدون كتابة فوقه).");
                        }
                        foreach (var nf in nameFail) { long nsz = 0; try { nsz = new FileInfo(nf).Length; } catch { } done++; failCount++; cfail++; doneBytes += nsz; failed.Add(r.cat.Name + "  |  " + Path.GetFileName(nf)); }
                        sync(); PostXfer("⚡ " + r.cat.Name);
                        var pushedOk = new List<string>();   // 13.10: للفحص الإعلامي (المعرض) بعد القسم
                        if (files.Length > 0)
                        {
                            long batchBytes = 0; foreach (var f in files) { try { batchBytes += new FileInfo(f).Length; } catch { } }
                            Log("  ⚡ نقل سريع (دفعة واحدة)...");
                            string pushArgs = "-s " + d.Id + " push " + Shell.Q(r.local + Path.DirectorySeparatorChar + ".") + " " + Shell.Q(r.dp);
                            Shell.Run("adb", Shell.AdbShell(d.Id, "mkdir -p " + Shell.Sh(r.dp)));
                            // 13.10: تقدّم حي أثناء الدفعة — نقيس نمو المجلد على الهدف (du) كل 4 ثواني، بحدود حجم الدفعة
                            long baseB = AdbDirBytes(d, r.dp); long bytesBefore = doneBytes; int polling = 0;
                            var poll = new System.Threading.Timer(_ =>
                            {
                                if (System.Threading.Interlocked.Exchange(ref polling, 1) == 1) return;
                                try
                                {
                                    long now = AdbDirBytes(d, r.dp);
                                    if (now >= 0 && baseB >= 0)
                                    {
                                        long grown = Math.Max(0, Math.Min(now - baseB, batchBytes));
                                        System.Threading.Interlocked.Exchange(ref xDoneBytes, bytesBefore + grown);
                                        PostXfer("⚡ " + r.cat.Name);
                                    }
                                }
                                catch { }
                                finally { System.Threading.Interlocked.Exchange(ref polling, 0); }
                            }, null, 4000, 4000);
                            (bool ok, string outp) batch;
                            try { batch = Shell.RunStream("adb", pushArgs, null, cancel, CatTimeoutMs(batchBytes)); }
                            finally { poll.Dispose(); }
                            if (cancel()) aborted = true;
                            else if (IsDisconnect(batch.outp))
                            {
                                Log("  ⏳ انقطع الهاتف أثناء الدفعة — بانتظار عودته...");
                                if (Devices.WaitForAdb(d, 10))
                                {
                                    Log("  ✔ عاد الاتصال — إعادة المحاولة.");
                                    Shell.Run("adb", Shell.AdbShell(d.Id, "mkdir -p " + Shell.Sh(r.dp)));
                                    batch = Shell.RunStream("adb", pushArgs, null, cancel, CatTimeoutMs(batchBytes));   // (بدون قياس حي بإعادة المحاولة)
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
                                    done++; okCount++; cok++; cbytes += sz; totalBytes += sz; doneBytes += sz;
                                    pushedOk.Add(r.dp + "/" + rel);
                                }
                                SetProgress((double)done / total * 100); sync(); PostXfer("⚡ " + r.cat.Name);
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
                                        done++; doneBytes += sz; SetCurrent("⇄ " + name + "  (" + done + "/" + total + ")");
                                        string destRemote = r.dp + "/" + rel;
                                        int slash = destRemote.LastIndexOf('/'); string destDir = slash > 0 ? destRemote.Substring(0, slash) : r.dp;
                                        if (madeDirs.Add(destDir)) Shell.Run("adb", Shell.AdbShell(d.Id, "mkdir -p " + Shell.Sh(destDir)));
                                        var pr = Shell.RunStream("adb", "-s " + d.Id + " push " + Shell.Q(f) + " " + Shell.Q(destRemote), null, cancel, FileTimeoutMs(sz));
                                        bool vok = false;
                                        if (pr.ok && !AdbHasStatC(d))
                                        {
                                            long rsz; vok = AdbSizesViaLs(d, new[] { destRemote }).TryGetValue(destRemote, out rsz) && rsz == sz;   // 13.10: بديل stat
                                        }
                                        else if (pr.ok)
                                        {
                                            var stt = Shell.Run("adb", Shell.AdbShell(d.Id, "stat -c %s " + Shell.Sh(destRemote)), 30000);
                                            long rsz = 0; long.TryParse((stt.outp ?? "").Trim(), out rsz);
                                            vok = (rsz == sz && sz > 0) || (sz == 0 && stt.ok);
                                        }
                                        if (vok) { okCount++; cok++; cbytes += sz; totalBytes += sz; pushedOk.Add(destRemote); Log("  [" + done + "/" + total + "]  ✔ " + name + "  (" + FmtSize(sz) + ")"); }
                                        else
                                        {
                                            failCount++; cfail++; failed.Add(r.cat.Name + "  |  " + name);
                                            Log("  [" + done + "/" + total + "]  ✗ فشل/لم يتحقق: " + name); LogError("نقل/" + r.cat.Name, name + " | " + Trim(pr.outp));
                                            // حذف النسخة الناقصة (ملفنا الجديد فقط)
                                            Shell.Run("adb", Shell.AdbShell(d.Id, "rm -f " + Shell.Sh(destRemote)), 30000);
                                        }
                                        SetProgress((double)done / total * 100); sync(); PostXfer("⇄ " + name);
                                        if (cancel()) { aborted = true; break; }
                                        if (!pr.ok && IsDisconnect(pr.outp)) { aborted = true; break; }
                                    }
                                }
                            }
                        }
                        // 13.10: نطلب من الهاتف فهرسة الملفات الجديدة حتى تبين بالمعرض (حتى لو انلغى النقل — الملفات المؤكّدة تبقى)
                        if (pushedOk.Count > 0 && !(aborted && !cancel()))
                        {
                            Log("  🖼 فهرسة الملفات الجديدة بالمعرض (" + pushedOk.Count + " ملف)...");
                            string scanNote = null;
                            try { scanNote = AdbMediaScan(d, pushedOk, null); } catch (Exception exs) { LogError("فحص الوسائط", exs.Message); }
                            if (scanNote != null) { Log("  ℹ " + scanNote); if (!endNotes.Contains(scanNote)) endNotes.Add(scanNote); }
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
                                done++; doneBytes += bytes;
                                if (okf) { okCount++; cok++; cbytes += bytes; totalBytes += bytes; Log("  [" + done + "/" + total + "]  ✔ " + name + "  (" + FmtSize(bytes) + ")"); }
                                else { failCount++; cfail++; failed.Add(r.cat.Name + "  |  " + name); Log("  [" + done + "/" + total + "]  ✗ فشل/لم يكتمل: " + name); LogError("MTP/" + r.cat.Name, name); }
                                SetProgress((double)done / total * 100); sync(); SetCurrent("⇄ " + name); PostXfer("⇄ " + name);
                            },
                            cancel);
                        if (mtpCancelled || cancel()) aborted = true;
                        fastDone = true;   // تم التعامل مع القسم عبر MTP — لا نكرّر بالمسار ملف-ملف
                    }

                    // === المسار ملف ملف (آيفون) ===
                    // 13.10: نفس سياسة أندرويد — لا كتابة فوق ملف موجود (اسم مكرر → "name (1).ext")، إنشاء المجلدات،
                    // حذف الملف الناقص عند الفشل/الإلغاء، وتحقق بعد القسم إن الملفات موجودة فعلاً على الآيفون.
                    if (!fastDone && !aborted)
                    {
                        string[] files = r.files;
                        var existing = IosRemoteList(d, r.dp);
                        if (existing == null)
                        {
                            Log("  ⛔ تعذّرت قراءة ملفات الآيفون — ما ننقل هذا القسم حتى ما نكتب فوق ملفات موجودة.");
                            foreach (var f in files) { long z = 0; try { z = new FileInfo(f).Length; } catch { } done++; failCount++; cfail++; doneBytes += z; failed.Add(r.cat.Name + "  |  " + Path.GetFileName(f)); }
                            sync(); PostXfer("⛔ " + r.cat.Name);
                            files = new string[0];
                        }
                        else
                        {
                            var notes = new List<string>(); var nameFail = new List<string>();
                            files = IosResolveNames(existing, r.dp, r.local, files, notes, nameFail);
                            foreach (var n in notes) Log("  ✎ اسم موجود على الآيفون — حُفظ باسم جديد: " + n);
                            foreach (var nf in nameFail) { long z = 0; try { z = new FileInfo(nf).Length; } catch { } done++; failCount++; cfail++; doneBytes += z; failed.Add(r.cat.Name + "  |  " + Path.GetFileName(nf)); }
                            if (files.Length > 0) IosEnsureDirs(d, r.dp, r.local, tmp);
                        }
                        var pushedIos = new List<(string remote, long sz, string name)>();
                        foreach (var f in files)
                        {
                            string rel = f.Substring(r.local.Length).TrimStart('\\', '/').Replace('\\', '/');
                            string name = Path.GetFileName(f);
                            string destRemote = r.dp.TrimEnd('/') + "/" + rel;
                            long sz = 0; try { sz = new FileInfo(f).Length; } catch { }
                            done++; doneBytes += sz;
                            SetCurrent("⇄ " + name + "   (" + done + "/" + total + ")");
                            bool ok; string err = "";
                            try
                            {
                                var pr = Shell.RunStream("pymobiledevice3", "afc push " + Shell.Q(f) + " " + Shell.Q(destRemote) + " --udid " + d.Id, null, cancel, FileTimeoutMs(sz));
                                ok = pr.ok; err = pr.outp;
                            }
                            catch (Exception ex) { ok = false; err = ex.Message; }

                            if (ok) { okCount++; cok++; cbytes += sz; totalBytes += sz; pushedIos.Add((destRemote, sz, name)); Log("  [" + done + "/" + total + "]  ✔ " + name + "  (" + FmtSize(sz) + ")"); }
                            else
                            {
                                failCount++; cfail++; failed.Add(r.cat.Name + "  |  " + name);
                                Log("  [" + done + "/" + total + "]  ✗ فشل: " + name); LogError("نقل/" + r.cat.Name, name + " | " + Trim(err));
                                // حذف النسخة الناقصة (اسمنا الجديد فقط — مضمون ما كان موجود قبل)
                                if (!IsDisconnect(err)) { try { Shell.Run("pymobiledevice3", "afc rm " + Shell.Q(destRemote) + " --udid " + d.Id, 30000); } catch { } }
                            }
                            SetProgress((double)done / total * 100);
                            sync(); PostXfer("⇄ " + name);

                            // كشف انقطاع الهاتف أو إلغاء المستخدم — نوقف بأمان
                            if (!ok && IsDisconnect(err)) { aborted = true; break; }
                            if (cancel()) { aborted = true; break; }
                        }
                        // تحقق: كل ملف «ناجح» لازم يظهر بقائمة الآيفون (AFC ما يعطي الحجم، فالتحقق هنا بالوجود فقط)
                        if (pushedIos.Count > 0 && !(aborted && !cancel()))
                        {
                            var after = IosRemoteList(d, r.dp);
                            if (after != null)
                                foreach (var pi in pushedIos)
                                {
                                    if (after.Contains(pi.remote)) continue;
                                    okCount--; cok--; cbytes -= pi.sz; totalBytes -= pi.sz;
                                    failCount++; cfail++; failed.Add(r.cat.Name + "  |  " + pi.name + " (ما ظهر على الآيفون بعد النسخ)");
                                }
                            sync();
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
                    if (d.Kind == "ios" && okCount > 0) endNotes.Add(IosPhotosNote(null));
                    string arep = SaveReportDetailed(s, d, total, okCount, failCount, totalBytes, asecs, catStats, failed, endNotes);
                    xLastReport = arep;
                    sync();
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
                if (failCount > 0 && vendorNote != null && !endNotes.Contains(vendorNote)) endNotes.Add(vendorNote);
                // 13.10: وجهة آيفون — الصور المكتوبة على DCIM عبر AFC ما تنضاف لتطبيق الصور (آبل ما تسمح لبرامج خارجية).
                // نحتفظ بنسخة على الكمبيوتر ونشرح للمستخدم بصراحة وين الملفات وشلون يوصلها للصور — بدون ادّعاء نجاح غير حقيقي.
                string doneStatus = "✅ اكتمل النقل";
                string doneToast = "اكتمل النقل: نجح " + okCount + "، فشل " + failCount;
                if (d.Kind == "ios" && okCount > 0)
                {
                    string keep = null;
                    try
                    {
                        keep = Path.Combine(ExportsDir, "To_iPhone_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
                        Directory.CreateDirectory(keep);
                        foreach (var r in plan)
                            if (Directory.Exists(r.local)) Directory.Move(r.local, Path.Combine(keep, Path.GetFileName(r.local)));
                    }
                    catch (Exception exk) { LogError("نسخة الآيفون على الكمبيوتر", exk.Message); try { if (keep != null && !Directory.EnumerateFileSystemEntries(keep).Any()) { Directory.Delete(keep); keep = null; } } catch { keep = null; } }
                    string iosNote = IosPhotosNote(keep);
                    endNotes.Add(iosNote);
                    Log(""); Log("ℹ " + iosNote);
                    doneStatus = "✅ انتسخت الملفات لذاكرة الآيفون (اقرأ الملاحظة)";
                    doneToast = "انتسخ " + okCount + " ملف لذاكرة الآيفون، بس غالباً ما تبين بتطبيق الصور — التفاصيل بالتقرير.";
                }
                else if (endNotes.Count > 0) doneToast += " — " + endNotes[0];
                string repPath = SaveReportDetailed(s, d, total, okCount, failCount, totalBytes, secs, catStats, failed, endNotes);
                xLastReport = repPath;
                Log("✅ انتهى — التقرير المفصّل انفتح تلقائياً.");
                LogOp(string.Format("تم نقل {0} ملف بنجاح ({1})", okCount, FmtSize(totalBytes)));
                finishedOk = true;
                sync(); PostXfer(doneStatus);
                final(doneStatus, okCount, doneToast);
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
            bool hasStat = AdbHasStatC(d);
            if (!hasStat) got = AdbSizesViaLs(d, keys);         // 13.10: أجهزة بدون «stat -c» — «ls -l» بدلها
            for (int i = 0; hasStat && i < keys.Count; i += 100)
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
