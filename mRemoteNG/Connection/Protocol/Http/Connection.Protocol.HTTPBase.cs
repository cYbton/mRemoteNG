using System;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Web.WebView2.Core;
using mRemoteNG.Tools;
using mRemoteNG.App;
using mRemoteNG.UI.Tabs;
using mRemoteNG.Resources.Language;
using System.Runtime.Versioning;
using System.Windows.Forms.VisualStyles;
using System.IO;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using mRemoteNG.UI.Window;
using WeifenLuo.WinFormsUI.Docking;


namespace mRemoteNG.Connection.Protocol.Http
{
    [SupportedOSPlatform("windows")]
    public class HTTPBase : ProtocolBase
    {
        #region Private Properties

        private Control _wBrowser;
        private string _tabTitle;
        protected string httpOrS;
        protected int defaultPort;
        private string _userDataFolder;
        private CoreWebView2Environment? _webView2Environment;
        private Task _webView2InitializationTask;

        // sysprep fork: login to the web interface's login form (see WebLogin)
        private readonly WebLogin _webLogin = new();
        private System.Windows.Forms.Timer? _automaticLoginTimer;
        private DateTime _automaticLoginUntil;

        // sysprep fork: tabs opened from a page (see CoreWebView2_NewWindowRequested) share the opener's user data
        // folder, which is deleted when its last tab closes
        private static readonly ConditionalWeakTable<ConnectionInfo, HTTPBase> PopupOpeners = new();
        private static readonly Dictionary<string, int> UserDataFolderUsers = new(StringComparer.OrdinalIgnoreCase);
        private bool _userDataFolderReleased;

        #endregion

        #region Public Methods

        protected HTTPBase(RenderingEngine renderingEngine)
        {
            try
            {
                if (renderingEngine == RenderingEngine.EdgeChromium)
                {
                    // Create a unique user data folder for each WebView2 instance
                    // This prevents session sharing between multiple HTTP/HTTPS connections
                    _userDataFolder = Path.Combine(
                        Path.GetTempPath(),
                        "mRemoteNG_WebView2",
                        Guid.NewGuid().ToString()
                    );
                    
                    Control = new Microsoft.Web.WebView2.WinForms.WebView2()
                    {
                        Dock = DockStyle.Fill,
                    };
                }
                else
                {
                    Control = new WebBrowser();
                }
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddExceptionStackTrace(Language.HttpConnectionFailed, ex);
            }
        }

        public override bool Initialize()
        {
            base.Initialize();

            try
            {
                if (InterfaceControl.Parent is ConnectionTab objConnectionTab) _tabTitle = objConnectionTab.TabText;
            }
            catch (Exception)
            {
                _tabTitle = "";
            }

            try
            {
                _wBrowser = Control;

                if (InterfaceControl.Info.RenderingEngine == RenderingEngine.EdgeChromium)
                {
                    Microsoft.Web.WebView2.WinForms.WebView2 edge = (Microsoft.Web.WebView2.WinForms.WebView2)_wBrowser;
                    edge.CoreWebView2InitializationCompleted += Edge_CoreWebView2InitializationCompleted;
                    
                    // Initialize WebView2 with unique user data folder asynchronously
                    _webView2InitializationTask = InitializeWebView2Async(edge);
                    AddLoginBar(edge);
                }
                else
                {
                    WebBrowser objWebBrowser = (WebBrowser)_wBrowser;
                    objWebBrowser.ScrollBarsEnabled = true;

                    // http://stackoverflow.com/questions/4655662/how-to-ignore-script-errors-in-webbrowser
                    objWebBrowser.ScriptErrorsSuppressed = true;

                    objWebBrowser.Navigated += WBrowser_Navigated;
                    objWebBrowser.DocumentTitleChanged += WBrowser_DocumentTitleChanged;
                }

                return true;
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddExceptionStackTrace(Language.HttpSetPropsFailed, ex);
                return false;
            }
        }

        private async Task InitializeWebView2Async(Microsoft.Web.WebView2.WinForms.WebView2 webView2)
        {
            try
            {
                // sysprep fork: a tab opened from a page shares the browser session of the tab it came from
                ConnectionInfo info = InterfaceControl.Info;
                bool isPopup = PopupOpeners.TryGetValue(info, out HTTPBase? opener) && opener._webView2Environment != null;
                if (isPopup)
                {
                    PopupOpeners.Remove(info);
                    _userDataFolder = opener!._userDataFolder;
                    _webView2Environment = opener._webView2Environment;
                }
                else
                {
                    // Create the WebView2 environment with a unique user data folder
                    _webView2Environment = await CoreWebView2Environment.CreateAsync(null, _userDataFolder);
                }
                lock (UserDataFolderUsers)
                    UserDataFolderUsers[_userDataFolder] = UserDataFolderUsers.GetValueOrDefault(_userDataFolder) + 1;

                // Initialize the WebView2 control with the custom environment
                await webView2.EnsureCoreWebView2Async(_webView2Environment);

                // new windows become tabs
                webView2.CoreWebView2.NewWindowRequested += CoreWebView2_NewWindowRequested;
                if (isPopup) webView2.CoreWebView2.DocumentTitleChanged += CoreWebView2_DocumentTitleChanged;
                webView2.CoreWebView2.ServerCertificateErrorDetected += CoreWebView2_ServerCertificateErrorDetected;
                webView2.CoreWebView2.BasicAuthenticationRequested += CoreWebView2_BasicAuthenticationRequested;
                StartAutomaticLogin(webView2);
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddExceptionStackTrace(Language.HttpSetPropsFailed, ex);
            }
        }

        public override bool Connect()
        {
            try
            {
                if (InterfaceControl.Info.RenderingEngine == RenderingEngine.EdgeChromium)
                {
                    var webView2 = (Microsoft.Web.WebView2.WinForms.WebView2)_wBrowser;
                    
                    // Wait for WebView2 initialization to complete before connecting
                    if (_webView2InitializationTask != null && !_webView2InitializationTask.IsCompleted)
                    {
                        // Schedule navigation after initialization completes
                        _webView2InitializationTask.ContinueWith(t =>
                        {
                            if (t.IsCompletedSuccessfully && webView2.CoreWebView2 != null)
                            {
                                // Use Invoke to ensure we're on the UI thread
                                if (webView2.InvokeRequired)
                                {
                                    webView2.Invoke(new Action(() => webView2.Source = new Uri(GetUrl())));
                                }
                                else
                                {
                                    webView2.Source = new Uri(GetUrl());
                                }
                            }
                            else if (t.IsFaulted)
                            {
                                Runtime.MessageCollector.AddExceptionStackTrace(Language.HttpConnectFailed, t.Exception);
                            }
                        }, 
                        // Use UI thread scheduler if available, otherwise use default
                        System.Threading.SynchronizationContext.Current != null 
                            ? TaskScheduler.FromCurrentSynchronizationContext() 
                            : TaskScheduler.Default);
                    }
                    else if (webView2.CoreWebView2 != null)
                    {
                        // WebView2 is already initialized, navigate immediately
                        webView2.Source = new Uri(GetUrl());
                    }
                }
                else
                {
                    ((WebBrowser)_wBrowser).Navigate(GetUrl());

                }

                base.Connect();
                return true;
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddExceptionStackTrace(Language.HttpConnectFailed, ex);
                return false;
            }
        }

        // sysprep fork: a page that opens a new window (target=_blank, window.open - e.g. "Open Citrix Licensing
        // Manager" in Web Studio) gets a new tab right of this one instead of a browser window: with this connection's
        // credentials and the same browser session (cookies). The tab isn't added to the connection tree.
        private void CoreWebView2_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            ConnectionInfo? source = InterfaceControl?.Info;
            if (source == null || !Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;

            try
            {
                ConnectionInfo popup = new();
                popup.CopyFrom(DefaultConnectionInfo.Instance);
                popup.Name = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
                popup.Hostname = uri.AbsoluteUri;
                popup.Protocol = uri.Scheme == Uri.UriSchemeHttps ? ProtocolType.HTTPS : ProtocolType.HTTP;
                popup.SetDefaultPort(); // GetUrl takes the full URL as it is
                popup.RenderingEngine = source.RenderingEngine;
                popup.Username = source.Username;
                popup.Domain = source.Domain;
                popup.Password = source.Password;
                popup.Icon = source.Icon;
                popup.Panel = string.IsNullOrEmpty(source.Panel) ? Language.General : source.Panel;
                popup.IsQuickConnect = true;
                PopupOpeners.AddOrUpdate(popup, this);

                ConnectionTab? tab = InterfaceControl.Parent as ConnectionTab;
                DockPane? pane = tab?.Pane;
                int index = tab != null && pane != null ? pane.DisplayingContents.IndexOf(tab) : -1;
                Runtime.ConnectionInitiator.OpenConnection(popup, ConnectionInfo.Force.DoNotJump,
                    tab?.DockPanel?.FindForm() as ConnectionWindow, pane, index >= 0 ? index + 1 : null);
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddExceptionStackTrace($"Opening {e.Uri} in a new tab failed", ex);
            }
        }

        // sysprep fork: a tab opened from a page shows the page's title
        private void CoreWebView2_DocumentTitleChanged(object? sender, object e)
        {
            if (sender is not CoreWebView2 core || InterfaceControl?.Parent is not ConnectionTab tab) return;
            string title = core.DocumentTitle?.Trim() ?? "";
            if (title.Length == 0) return;
            if (title.Length > 40) title = title[..37] + "...";
            tab.TabText = title.Replace("&", "&&");
        }

        // sysprep fork: the lab's web interfaces (firewall, Citrix, ...) use self-signed certificates - accepted in
        // this tab instead of showing the certificate warning page
        private void CoreWebView2_ServerCertificateErrorDetected(object? sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e)
        {
            e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
        }

        // sysprep fork: the connection's username and password answer an HTTP authentication prompt (Basic/NTLM,
        // e.g. Windows Admin Center); a login form on the page itself is filled in by WebLogin
        private void CoreWebView2_BasicAuthenticationRequested(object? sender, CoreWebView2BasicAuthenticationRequestedEventArgs e)
        {
            ConnectionInfo? info = InterfaceControl?.Info;
            if (info == null || string.IsNullOrEmpty(info.Username)) return;
            e.Response.UserName = string.IsNullOrEmpty(info.Domain) || info.Username.Contains('\\') || info.Username.Contains('@')
                ? info.Username
                : $@"{info.Domain}\{info.Username}";
            e.Response.Password = info.Password ?? string.Empty;
        }

        // sysprep fork: a browser-like bar above the page - back, forward and reload as icons, "Log in" (fills in the
        // connection's username and password and presses Enter, for when the automatic login didn't catch the form)
        // and an address bar that shows the current URL and goes to a typed one on Enter
        private void AddLoginBar(Microsoft.Web.WebView2.WinForms.WebView2 webView2)
        {
            ToolStrip bar = new()
            {
                Dock = DockStyle.Top,
                GripStyle = ToolStripGripStyle.Hidden,
                CanOverflow = false,
                Padding = new Padding(4, 2, 4, 2)
            };

            ToolStripButton back = GlyphButton("\uE72B", "Back");
            back.Click += (sender, args) => { if (webView2.CanGoBack) webView2.GoBack(); };
            ToolStripButton forward = GlyphButton("\uE72A", "Forward");
            forward.Click += (sender, args) => { if (webView2.CanGoForward) webView2.GoForward(); };
            ToolStripButton reload = GlyphButton("\uE72C", "Reload");
            reload.Click += (sender, args) => webView2.CoreWebView2?.Reload();
            back.Enabled = forward.Enabled = false;

            ToolStripButton login = new("Log in", mRemoteNG.Properties.Resources.Key_16x)
            {
                ToolTipText = "Fill in the connection's username and password and press Enter",
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
                Margin = new Padding(6, 1, 0, 2)
            };
            login.Click += async (sender, args) =>
            {
                if (webView2.CoreWebView2 == null) return;
                webView2.Focus();
                if (!await _webLogin.LoginAsync(webView2.CoreWebView2, InterfaceControl.Info.Username ?? "", InterfaceControl.Info.Password ?? "", automatic: false))
                    Runtime.MessageCollector.AddMessage(mRemoteNG.Messages.MessageClass.InformationMsg, "No login form found on this page, or the connection has no username.", true);
            };

            ToolStripTextBox address = new() { AutoSize = false, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(6, 1, 2, 1) };
            address.KeyDown += (sender, args) =>
            {
                if (args.KeyCode != Keys.Enter || webView2.CoreWebView2 == null) return;
                args.SuppressKeyPress = true;
                string url = address.Text.Trim();
                if (url.Length == 0) return;
                if (!url.Contains("://")) url = httpOrS + "://" + url;
                try
                {
                    webView2.CoreWebView2.Navigate(url);
                    webView2.Focus();
                }
                catch (ArgumentException)
                {
                    Runtime.MessageCollector.AddMessage(mRemoteNG.Messages.MessageClass.WarningMsg, $"Not a valid address: {url}", true);
                }
            };

            void UpdateNavigationState()
            {
                back.Enabled = webView2.CanGoBack;
                forward.Enabled = webView2.CanGoForward;
                if (!address.Focused) address.Text = webView2.Source?.ToString() ?? "";
            }
            webView2.SourceChanged += (sender, args) => UpdateNavigationState();
            webView2.NavigationCompleted += (sender, args) => UpdateNavigationState();

            bar.Items.AddRange([back, forward, reload, login, address]);

            // the address bar takes the width the buttons leave
            bar.Layout += (sender, args) =>
            {
                int width = bar.DisplayRectangle.Width - address.Margin.Horizontal;
                foreach (ToolStripItem item in bar.Items)
                    if (item != address) width -= item.Width + item.Margin.Horizontal;
                if (width > 50 && address.Width != width) address.Width = width;
            };

            mRemoteNG.Themes.ThemeManager themeManager = mRemoteNG.Themes.ThemeManager.getInstance();
            if (themeManager.ThemingActive)
                new WeifenLuo.WinFormsUI.Docking.VisualStudioToolStripExtender().SetStyle(bar, themeManager.ActiveTheme.Version, themeManager.ActiveTheme.Theme);
            if (themeManager.ActiveAndExtended)
            {
                address.BackColor = themeManager.ActiveTheme.ExtendedPalette.getColor("TextBox_Background");
                address.ForeColor = themeManager.ActiveTheme.ExtendedPalette.getColor("TextBox_Foreground");
            }
            // the icons' white fills dropped in a dark theme, as in the connection tree
            mRemoteNG.UI.DarkThemeIcons.ApplyTo(bar);

            InterfaceControl.Controls.Add(bar);
            bar.SendToBack(); // docked before the page, so the page fills the space below the bar
        }

        // A button showing a symbol of Windows' icon font (Segoe Fluent Icons on Windows 11, Segoe MDL2 Assets on
        // Windows 10) - the same back/forward/reload symbols as in Edge, in the theme's text color
        private static ToolStripButton GlyphButton(string glyph, string toolTip)
        {
            string family = Array.Exists(System.Drawing.FontFamily.Families, f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
            return new ToolStripButton(glyph)
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                Font = new System.Drawing.Font(family, 10F),
                ToolTipText = toolTip,
                AutoToolTip = false,
                Padding = new Padding(4, 0, 4, 0)
            };
        }
        // sysprep fork: tries the login form every second for 30 seconds - forms of Angular apps like Citrix
        // Web Studio appear only after the page has loaded. WebLogin stops after a login or a failed one.
        private void StartAutomaticLogin(Microsoft.Web.WebView2.WinForms.WebView2 webView2)
        {
            if (string.IsNullOrEmpty(InterfaceControl.Info.Username)) return;
            _automaticLoginUntil = DateTime.UtcNow.AddSeconds(30);
            _automaticLoginTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _automaticLoginTimer.Tick += async (sender, args) =>
            {
                if (DateTime.UtcNow > _automaticLoginUntil || _webLogin.AutomaticLoginDone || webView2.IsDisposed)
                {
                    _automaticLoginTimer?.Stop();
                    return;
                }
                if (webView2.CoreWebView2 == null) return;
                await _webLogin.LoginAsync(webView2.CoreWebView2, InterfaceControl.Info.Username ?? "", InterfaceControl.Info.Password ?? "", automatic: true);
            };
            _automaticLoginTimer.Start();
        }

        #endregion

        #region Private Methods

        private string GetUrl()
        {
            try
            {
                string strHost = InterfaceControl.Info.Hostname;

                if (InterfaceControl.Info.Port != defaultPort)
                {
                    if (strHost.EndsWith("/"))
                    {
                        strHost = strHost[..^1];
                    }

                    if (strHost.Contains(httpOrS + "://") == false)
                    {
                        strHost = httpOrS + "://" + strHost;
                    }

                    strHost = strHost + ":" + InterfaceControl.Info.Port;
                }
                else
                {
                    if (strHost.Contains(httpOrS + "://") == false)
                        strHost = httpOrS + "://" + strHost;
                }

                return strHost;
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddExceptionStackTrace(Language.HttpFailedUrlBuild, ex);
                return string.Empty;
            }
        }

        #endregion

        #region Events

        private void Edge_CoreWebView2InitializationCompleted(object sender, Microsoft.Web.WebView2.Core.CoreWebView2InitializationCompletedEventArgs e)
        {
            if (!e.IsSuccess)
            {
                Runtime.MessageCollector.AddExceptionStackTrace(Language.HttpFailedUrlBuild, e.InitializationException);
            }
        }

        private void WBrowser_Navigated(object sender, WebBrowserNavigatedEventArgs e)
        {
            if (_wBrowser is not WebBrowser objWebBrowser) return;

            // This can only be set once the WebBrowser control is shown, it will throw a COM exception otherwise.
            objWebBrowser.AllowWebBrowserDrop = false;

            objWebBrowser.Navigated -= WBrowser_Navigated;
        }

        private void WBrowser_DocumentTitleChanged(object sender, EventArgs e)
        {
            try
            {
                if (InterfaceControl.Parent is not ConnectionTab tabP) return;
                string shortTitle;
                if (((WebBrowser)_wBrowser).DocumentTitle.Length >= 15)
                {
                    shortTitle = ((WebBrowser)_wBrowser).DocumentTitle[..10] + "...";
                }
                else
                {
                    shortTitle = ((WebBrowser)_wBrowser).DocumentTitle;
                }

                if (!string.IsNullOrEmpty(_tabTitle))
                {
                   tabP.TabText = _tabTitle + @" - " + shortTitle;
                }
                else
                {
                   tabP.TabText = shortTitle;
                }
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddExceptionStackTrace(Language.HttpDocumentTileChangeFailed, ex);
            }
        }

        #endregion

        #region Cleanup

        public override void Close()
        {
            _automaticLoginTimer?.Stop();
            _automaticLoginTimer?.Dispose();
            _automaticLoginTimer = null;

            try
            {
                // Wait for initialization to complete before disposing (non-blocking approach)
                if (_webView2InitializationTask != null && !_webView2InitializationTask.IsCompleted)
                {
                    // Create a continuation to dispose after initialization completes
                    var cleanupTask = _webView2InitializationTask.ContinueWith(_ => 
                    {
                        DisposeWebView2Environment();
                    }, TaskScheduler.Default); // Use default scheduler to avoid UI thread issues
                    
                    // Give it a reasonable time to complete, but don't block indefinitely
                    // Using a background thread to avoid blocking UI thread
                    Task.Run(() =>
                    {
                        if (!cleanupTask.Wait(TimeSpan.FromSeconds(2)))
                        {
                            // Initialization is taking too long, log and continue
                            Runtime.MessageCollector.AddMessage(mRemoteNG.Messages.MessageClass.WarningMsg, 
                                "WebView2 initialization did not complete in time during cleanup");
                        }
                    });
                }
                else
                {
                    DisposeWebView2Environment();
                }
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddExceptionStackTrace("Error during HTTPBase cleanup", ex);
            }
            
            base.Close();
        }

        private void DisposeWebView2Environment()
        {
            try
            {
                // There is no Dispose method for CoreWebView2Environment, so just set to null
                _webView2Environment = null;

                // sysprep fork: the folder stays while another tab of the same browser session still uses it
                if (_userDataFolderReleased || string.IsNullOrEmpty(_userDataFolder)) return;
                _userDataFolderReleased = true;
                lock (UserDataFolderUsers)
                {
                    int users = UserDataFolderUsers.GetValueOrDefault(_userDataFolder);
                    if (users > 1)
                    {
                        UserDataFolderUsers[_userDataFolder] = users - 1;
                        return;
                    }
                    UserDataFolderUsers.Remove(_userDataFolder);
                }

                // Clean up the temporary user data folder
                if (Directory.Exists(_userDataFolder))
                {
                    try
                    {
                        // Verify the path is within the expected temp directory for safety
                        string tempPath = Path.GetTempPath();
                        string fullUserDataPath = Path.GetFullPath(_userDataFolder);
                        
                        if (fullUserDataPath.StartsWith(Path.GetFullPath(tempPath), StringComparison.OrdinalIgnoreCase) &&
                            fullUserDataPath.Contains("mRemoteNG_WebView2"))
                        {
                            Directory.Delete(_userDataFolder, true);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Log but don't throw - cleanup is best effort
                        Runtime.MessageCollector.AddExceptionStackTrace("Failed to clean up WebView2 user data folder", ex);
                    }
                }
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddExceptionStackTrace("Error disposing WebView2 environment", ex);
            }
        }

        #endregion

        #region Enums

        public enum RenderingEngine
        {
            [LocalizedAttributes.LocalizedDescription(nameof(Language.HttpInternetExplorer))]
            IE = 1,

            [LocalizedAttributes.LocalizedDescription(nameof(Language.HttpCEF))]
            EdgeChromium = 2
        }

        #endregion
    }
}
