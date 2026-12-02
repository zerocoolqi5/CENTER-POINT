// -*- coding: utf-8 -*-
// Center Point - قسم «المتجر الإلكتروني»: يفتح لوحة إدارة المتجر (الموقع) داخل البرنامج — partial class
// الفكرة: ما نعيد بناء المتجر داخل البرنامج؛ نفتح لوحة الإدارة الجاهزة (Supabase) بنافذة WebView2 منفصلة.
// الأمان:
//  - نافذة منفصلة عن الواجهة الرئيسية (webHome) ومجلد بيانات منفصل، وما تستقبل أي أوامر للبرنامج (بدون WebMessageReceived).
//  - تفتح موقع المحل بس. أي رابط ثاني (واتساب، فيسبوك...) ينفتح بالمتصفح العادي.
//  - ما ينحفظ بالبرنامج أي مفتاح أو كلمة سر: تسجيل الدخول يصير داخل اللوحة بحساب Supabase.
using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CenterPoint
{
    public partial class MainForm
    {
        // رابط المتجر الافتراضي (Cloudflare Workers). يتغيّر بدون إصدار جديد: "storeUrl" بملف app_settings.json
        const string StoreDefaultBase = "https://centerpoint-tech.zerocooliq5.workers.dev";
        string _storeBase;

        // الرابط الفعلي: الإعداد إذا صالح، وإلا الافتراضي (ينقرا مرة وحدة بكل تشغيل)
        string StoreBase
        {
            get
            {
                if (_storeBase == null)
                {
                    string custom = StoreUrlSetting;
                    string b = ValidStoreBase(custom);
                    if (b == null && !string.IsNullOrWhiteSpace(custom)) CpLog("WARN", "المتجر: رابط storeUrl غير صالح — نستخدم الرابط الافتراضي");
                    _storeBase = b ?? StoreDefaultBase;
                }
                return _storeBase;
            }
        }
        string StoreHost { get { return new Uri(StoreBase).IdnHost; } }
        string StoreAdminUrl { get { return StoreBase + "/admin.html"; } }
        string StoreRepairsUrl { get { return StoreBase + "/repairs.html"; } }
        // 13.10: «إدارة المحل (موحّد)» = أقسام لوحة الإدارة نفسها (/admin?view=X) بنفس النافذة المعزولة.
        // القائمة ثابتة هنا وبالموقع (admin.html: DEEP_VIEWS) — أي اسم ثاني يرجع للوحة الرئيسية.
        const string StoreViewAdmin = "";            // لوحة الإدارة (الرئيسية)
        const string StoreViewRepairs = "@repairs";  // مركز الصيانة (repairs.html)
        static readonly string[] StoreAdminViews = { "pos", "invoices", "customers", "stock", "orders" };
        static bool IsStoreAdminView(string v) { return v != null && Array.IndexOf(StoreAdminViews, v) >= 0; }
        string StoreCurrentUrl
        {
            get
            {
                if (storeView == StoreViewRepairs) return StoreRepairsUrl;
                if (IsStoreAdminView(storeView)) return StoreBase + "/admin?view=" + Uri.EscapeDataString(storeView);
                return StoreAdminUrl;
            }
        }

        // تحقق صارم: https مطلق + اسم نطاق، بلا اسم مستخدم/كلمة سر، بلا منفذ غير الافتراضي، بلا مسار أو استعلام
        static string ValidStoreBase(string s)
        {
            Uri u;
            if (string.IsNullOrWhiteSpace(s) || !Uri.TryCreate(s.Trim(), UriKind.Absolute, out u)) return null;
            if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort || u.UserInfo.Length != 0) return null;
            if (u.HostNameType != UriHostNameType.Dns || u.IdnHost.Length == 0) return null;
            if (u.AbsolutePath != "/" || u.Query.Length != 0 || u.Fragment.Length != 0) return null;
            return "https://" + u.IdnHost;
        }

        Panel pageStore; Button biStore, biStoreRepairs;
        Button biShopPos, biShopInvoices, biShopCustomers, biShopStock, biShopOrders; // إدارة المحل (موحّد)
        string storeView = StoreViewAdmin; // القسم المفتوح بنافذة المتجر
        WebView2 webStore; Label storeFallback, storeStatus;
        bool storeStarted = false;

        // مجلد بيانات خاص بالمتجر (خارج %TEMP% حتى ما ينمسح تسجيل الدخول مع تنظيف الملفات المؤقتة)
        static string StoreDataDir
        {
            get
            {
                string d = StoreDataDirPath;
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        void BuildStorePage()
        {
            pageStore = new Panel { Location = new Point(0, 0), Size = new Size(715, 660), BackColor = BG, Visible = false };
            Controls.Add(pageStore);

            // ===== شريط علوي: العنوان + الأزرار =====
            var bar = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = Color.FromArgb(12, 18, 34) };
            pageStore.Controls.Add(bar);

            var title = new Label { Text = "🛒 المتجر الإلكتروني", ForeColor = Color.FromArgb(77, 166, 255), BackColor = Color.Transparent, Dock = DockStyle.Right, Width = 230, TextAlign = ContentAlignment.MiddleRight, Font = new Font("Arial", 14, FontStyle.Bold), Padding = new Padding(0, 0, 14, 0) };
            bar.Controls.Add(title);
            Tr(title, "🛒 المتجر الإلكتروني", "🛒 Online Store");

            var btnReload = StoreBarButton("🔄 تحديث", 12);
            btnReload.Click += (s, e) => StoreReload();
            Tr(btnReload, "🔄 تحديث", "🔄 Reload");
            var btnBrowser = StoreBarButton("🌐 فتح بالمتصفح", 124);
            btnBrowser.Click += (s, e) => OpenUrl(StoreCurrentUrl);
            Tr(btnBrowser, "🌐 فتح بالمتصفح", "🌐 Open in browser");
            var btnLogout = StoreBarButton("🚪 تسجيل خروج", 236);
            btnLogout.Click += async (s, e) => await StoreLogout();
            Tr(btnLogout, "🚪 تسجيل خروج", "🚪 Sign out");
            bar.Controls.Add(btnReload); bar.Controls.Add(btnBrowser); bar.Controls.Add(btnLogout);

            storeStatus = new Label { Text = "", ForeColor = Color.FromArgb(140, 160, 200), BackColor = Color.Transparent, Location = new Point(350, 16), Size = new Size(130, 20), TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Arial", 9) };
            bar.Controls.Add(storeStatus);

            // ===== رسالة بديلة (ماكو نت / WebView2 غير متوفر) =====
            storeFallback = new Label { Visible = false, Dock = DockStyle.Fill, ForeColor = Color.White, BackColor = BG, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Arial", 12, FontStyle.Bold), Cursor = Cursors.Hand };
            storeFallback.Click += (s, e) => StoreReload();
            pageStore.Controls.Add(storeFallback);
            storeFallback.BringToFront();
        }

        Button StoreBarButton(string text, int x)
        {
            var b = new Button { Text = text, Location = new Point(x, 10), Size = new Size(106, 32), BackColor = CARD, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Arial", 9, FontStyle.Bold), Cursor = Cursors.Hand };
            b.FlatAppearance.BorderColor = BLUE;
            return b;
        }

        // تُستدعى من ShowPage — النافذة تنبني أول مرة يفتح القسم بس (حتى ما تاكل ذاكرة بالأجهزة القديمة)
        void StoreShown()
        {
            if (!storeStarted) { storeStarted = true; InitStoreWeb(); }
        }

        // من القائمة الجانبية: لوحة الإدارة، مركز الصيانة، أو قسم من «إدارة المحل (موحّد)» — نفس النافذة المعزولة
        void StoreGo(string view)
        {
            if (view != StoreViewAdmin && view != StoreViewRepairs && !IsStoreAdminView(view))
            {
                CpLog("WARN", "المتجر: قسم غير معروف — نفتح لوحة الإدارة");
                view = StoreViewAdmin;
            }
            storeView = view;
            ShowPage("store");
            // نفتح القسم دائماً، حتى لو نفس الزر: المستخدم ممكن تنقّل داخل الصفحة وصار بقسم ثاني
            if (webStore != null && webStore.CoreWebView2 != null) StoreReload();
        }

        // تمييز زر المتجر/الصيانة/إدارة المحل المفتوح بالقائمة الجانبية (تُستدعى من ShowPage)
        void StoreSideActive(string page)
        {
            bool st = page == "store";
            if (biStore != null) SideActive(biStore, st && storeView == StoreViewAdmin);
            if (biStoreRepairs != null) SideActive(biStoreRepairs, st && storeView == StoreViewRepairs);
            if (biShopPos != null) SideActive(biShopPos, st && storeView == "pos");
            if (biShopInvoices != null) SideActive(biShopInvoices, st && storeView == "invoices");
            if (biShopCustomers != null) SideActive(biShopCustomers, st && storeView == "customers");
            if (biShopStock != null) SideActive(biShopStock, st && storeView == "stock");
            if (biShopOrders != null) SideActive(biShopOrders, st && storeView == "orders");
        }

        async void InitStoreWeb()
        {
            try
            {
                storeStatus.Text = "⏳ جاري التحميل...";
                if (File.Exists(StoreLogoutPendingFile) && !WipeStoreDataDir())
                {
                    // الجلسة القديمة بعدها موجودة: ما نفتح اللوحة حتى ما يرجع الحساب مفتوح
                    CpLog("WARN", "المتجر: تعذّر مسح الجلسة المعلّقة");
                    storeStarted = false; storeStatus.Text = "";
                    storeFallback.Text = "لازم تسد البرنامج وتفتحه حتى يكمل تسجيل الخروج.";
                    storeFallback.Visible = true; storeFallback.BringToFront();
                    return;
                }
                webStore = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = BG };
                pageStore.Controls.Add(webStore);
                webStore.BringToFront();
                storeFallback.BringToFront();

                var env = await CoreWebView2Environment.CreateAsync(null, StoreDataDir, null);
                await webStore.EnsureCoreWebView2Async(env);
                var wv = webStore.CoreWebView2;
                wv.Settings.IsStatusBarEnabled = false;
                wv.Settings.AreDevToolsEnabled = false;
                wv.Settings.IsWebMessageEnabled = false;      // اللوحة ما تكدر ترسل أوامر للبرنامج
                wv.Settings.IsPasswordAutosaveEnabled = false; // جهاز المحل مشترك — لا نحفظ كلمات السر

                // يسمح بموقع المحل بس؛ أي رابط ثاني ينفتح بالمتصفح العادي
                wv.NavigationStarting += (s, e) =>
                {
                    if (!IsStoreUrl(e.Uri) && !IsInternalUrl(e.Uri))
                    {
                        e.Cancel = true;
                        if (IsSafeExternal(e.Uri)) OpenUrl(e.Uri);
                    }
                };
                wv.NewWindowRequested += (s, e) =>
                {
                    e.Handled = true;
                    if (IsStoreUrl(e.Uri)) wv.Navigate(e.Uri);
                    else if (IsSafeExternal(e.Uri)) OpenUrl(e.Uri);
                };
                // الكاميرا (مسح الباركود) مسموحة لموقع المحل بس؛ بقية الصلاحيات مرفوضة
                wv.PermissionRequested += (s, e) =>
                {
                    bool ours = IsStoreUrl(e.Uri);
                    e.State = ours && e.PermissionKind == CoreWebView2PermissionKind.Camera
                        ? CoreWebView2PermissionState.Allow
                        : CoreWebView2PermissionState.Deny;
                };
                wv.NavigationCompleted += (s, e) =>
                {
                    if (e.IsSuccess)
                    {
                        storeFallback.Visible = false; storeStatus.Text = "✅ متصل";
                    }
                    else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    {
                        storeStatus.Text = "⚠ غير متصل";
                        storeFallback.Text = "تعذّر فتح المتجر.\n\nتأكد من اتصال الإنترنت، ثم اضغط هنا أو على «🔄 تحديث».\n\n(" + e.WebErrorStatus + ")";
                        storeFallback.Visible = true; storeFallback.BringToFront();
                        CpLog("WARN", "المتجر: تعذّر التحميل — " + e.WebErrorStatus);
                    }
                };
                wv.Navigate(StoreCurrentUrl);
                CpLog("INFO", "المتجر: فتح " + StoreCurrentUrl);
            }
            catch (Exception ex)
            {
                storeStatus.Text = "";
                if (webStore != null) webStore.Visible = false;
                storeFallback.Text = "تعذّر تشغيل نافذة المتجر (WebView2).\n\nثبّت «WebView2 Runtime» من موقع مايكروسوفت ثم أعد تشغيل البرنامج.\nأو استخدم زر «🌐 فتح بالمتصفح».\n\n" + ex.Message;
                storeFallback.Visible = true; storeFallback.BringToFront();
                CpLog("ERR", "المتجر: فشل تشغيل WebView2 — " + ex.Message);
            }
        }

        bool IsStoreUrl(string uri)
        {
            Uri u;
            if (!Uri.TryCreate(uri ?? "", UriKind.Absolute, out u)) return false;
            return u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && string.Equals(u.IdnHost, StoreHost, StringComparison.OrdinalIgnoreCase);
        }

        // صفحات داخلية تحتاجها اللوحة نفسها (تنزيل نسخة احتياطية، صور) — مسموحة بنفس النافذة بس
        bool IsInternalUrl(string uri)
        {
            string low = (uri ?? "").ToLowerInvariant();
            return low.StartsWith("about:blank") || low.StartsWith("blob:https://" + StoreHost + "/") || low.StartsWith("data:");
        }

        // روابط خارجية مسموح نفتحها بالمتصفح (واتساب، اتصال، مواقع https)
        static bool IsSafeExternal(string uri)
        {
            Uri u;
            if (!Uri.TryCreate(uri ?? "", UriKind.Absolute, out u)) return false;
            return u.Scheme == Uri.UriSchemeHttps || u.Scheme == "tel" || u.Scheme == "mailto";
        }

        void StoreReload()
        {
            if (!storeStarted) { StoreShown(); return; }
            try
            {
                storeFallback.Visible = false; storeStatus.Text = "⏳ جاري التحميل...";
                if (webStore != null && webStore.CoreWebView2 != null) webStore.CoreWebView2.Navigate(StoreCurrentUrl);
                else { storeStarted = false; StoreShown(); }
            }
            catch (Exception ex) { CpLog("WARN", "المتجر: إعادة التحميل — " + ex.Message); }
        }

        // تسجيل خروج كامل: يمسح جلسة الدخول المحفوظة بهذي الحاسبة ويرجع لصفحة الدخول
        // ملف علامة: إذا فشل مسح الجلسة، تنمسح كاملة بأول تشغيل جاي قبل ما تنفتح النافذة
        static string StoreLogoutPendingFile
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CenterPoint", "store_logout.pending"); }
        }

        static string StoreDataDirPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CenterPoint", "StoreWebView2"); }
        }

        // يمسح مجلد جلسة المتجر بالكامل (فقط والنافذة مو شغالة)
        static bool WipeStoreDataDir()
        {
            try
            {
                if (Directory.Exists(StoreDataDirPath)) Directory.Delete(StoreDataDirPath, true);
                try { File.Delete(StoreLogoutPendingFile); } catch { }
                return true;
            }
            catch { return false; }
        }

        // تسجيل خروج كامل: يمسح جلسة الدخول المحفوظة بهذي الحاسبة. ما يگول «تم» إلا إذا المسح نجح فعلاً.
        async Task StoreLogout()
        {
            if (MessageBox.Show("تسجيل الخروج من لوحة المتجر على هذي الحاسبة؟", "المتجر الإلكتروني", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            bool ok = false;
            var wv = (webStore != null) ? webStore.CoreWebView2 : null;
            if (wv == null)
            {
                // النافذة ما انفتحت بهذا التشغيل: المجلد مو مقفول، نمسحه مباشرة
                ok = WipeStoreDataDir();
            }
            else
            {
                try
                {
                    await wv.Profile.ClearBrowsingDataAsync(
                        CoreWebView2BrowsingDataKinds.AllDomStorage | CoreWebView2BrowsingDataKinds.Cookies);
                    ok = true;
                }
                catch (Exception ex) { CpLog("WARN", "المتجر: مسح الجلسة (الطريقة 1) — " + ex.Message); }
                if (!ok)
                {
                    try
                    {
                        await wv.ExecuteScriptAsync("try{localStorage.clear();sessionStorage.clear();}catch(e){}");
                        wv.CookieManager.DeleteAllCookies();
                        ok = true;
                    }
                    catch (Exception ex) { CpLog("WARN", "المتجر: مسح الجلسة (الطريقة 2) — " + ex.Message); }
                }
            }

            if (ok)
            {
                CpLog("INFO", "المتجر: تسجيل خروج ومسح الجلسة");
                if (wv != null) StoreReload();
                MessageBox.Show("تم تسجيل الخروج من لوحة المتجر على هذي الحاسبة.", "المتجر الإلكتروني", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                // ما نگول «تم» والحساب بعده مفتوح: نسد النافذة ونخلي المسح الكامل لأول تشغيل جاي
                try { Directory.CreateDirectory(Path.GetDirectoryName(StoreLogoutPendingFile)); File.WriteAllText(StoreLogoutPendingFile, DateTime.Now.ToString("s")); } catch { }
                try { if (webStore != null) { webStore.Visible = false; webStore.Dispose(); webStore = null; } } catch { }
                storeStarted = false; storeStatus.Text = "";
                storeFallback.Text = "ما گدرت أسجّل الخروج بالكامل.\n\nسد البرنامج وافتحه، والجلسة تنمسح تلقائياً قبل ما تنفتح اللوحة.";
                storeFallback.Visible = true; storeFallback.BringToFront();
                CpLog("ERR", "المتجر: فشل تسجيل الخروج — الجلسة تنمسح بالتشغيل الجاي");
                MessageBox.Show("ما گدرت أسجّل الخروج بالكامل.\nسد البرنامج وافتحه، والجلسة تنمسح تلقائياً.", "المتجر الإلكتروني", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
