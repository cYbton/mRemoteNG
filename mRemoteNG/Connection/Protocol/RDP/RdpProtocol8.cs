using System;
using System.Drawing;
using System.Windows.Forms;
using AxMSTSCLib;
using mRemoteNG.App;
using mRemoteNG.Messages;
using MSTSCLib;
using mRemoteNG.Resources.Language;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace mRemoteNG.Connection.Protocol.RDP
{
    [SupportedOSPlatform("windows")]
    /* RDP v8 requires Windows 7 with:
		* https://support.microsoft.com/en-us/kb/2592687 
		* OR
		* https://support.microsoft.com/en-us/kb/2923545
		* 
		* Windows 8+ support RDP v8 out of the box.
		*/
    public class RdpProtocol8 : RdpProtocol7
    {
        private MsRdpClient8NotSafeForScripting RdpClient8 => (MsRdpClient8NotSafeForScripting)((AxHost)Control).GetOcx();

        protected override RdpVersion RdpProtocolVersion => RDP.RdpVersion.Rdc8;
        protected FormWindowState LastWindowState = FormWindowState.Minimized;

        // Debounce timer to reduce flickering during resize
        private System.Timers.Timer _resizeDebounceTimer;
        private Size _pendingResizeSize;
        private bool _hasPendingResize = false;

        // sysprep fork: the session's size as the server reports it (OnRemoteDesktopSizeChange) - a resize to
        // the size the session already has is skipped, each one makes the server rebuild the desktop
        private Size _sessionSize = Size.Empty;

        // sysprep fork: a resize request is checked a few seconds later against the size the server reports;
        // a request the server did not take (sent too early after the logon, or while the previous one was
        // still running) is sent again - before, the session kept its old size and the picture stayed scaled
        // (distorted, or with empty bars at the sides) until the window was moved or resized once more
        private Size _requestedSize = Size.Empty;
        private int _requestAttempts;
        private bool _sizeReportSeen;
        private bool _noSizeReports;
        private Timer _resizeCheckTimer;
        private const int ResizeCheckMilliseconds = 4000;
        private const int MaxResizeAttempts = 3;

        public RdpProtocol8()
        {
            // Initialize debounce timer (300ms delay).
            // Keep this in the constructor because it doesn't root the instance in any
            // external static object – it's safe for the temporary probing instances
            // created by RdpProtocolFactory.
            _resizeDebounceTimer = new System.Timers.Timer(300);
            _resizeDebounceTimer.AutoReset = false;
            _resizeDebounceTimer.Elapsed += ResizeDebounceTimer_Elapsed;
        }

        public override bool Initialize()
        {
            if (!base.Initialize())
                return false;

            if (RdpVersion < Versions.RDC81) return false; // minimum dll version checked, loaded MSTSCLIB dll version is not capable

            // Subscribe to static/external events here (not in the constructor) so that
            // temporary probing instances created by RdpProtocolFactory.RdpVersionSupported()
            // are not rooted and do not accumulate memory leaks or spurious callbacks.
            _frmMain.ResizeEnd += ResizeEnd;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            // sysprep fork: a tab that was in the background while the window changed size gets the new size
            // when it is shown (a hidden tab is not resized)
            InterfaceControl.VisibleChanged += InterfaceControl_VisibleChanged;
            _resizeCheckTimer = new Timer { Interval = ResizeCheckMilliseconds };
            _resizeCheckTimer.Tick += ResizeCheckTimer_Tick;
            _redrawAfterResizeTimer = new Timer { Interval = 1500 };
            _redrawAfterResizeTimer.Tick += RedrawAfterResizeTimer_Tick;

            // https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpextendedsettings-property
            if (connectionInfo.UseRestrictedAdmin)
            {
                SetExtendedProperty("RestrictedLogon", true);
            }
            else if (connectionInfo.UseRCG)
            {
                if (ShouldDisableCredentialsDelegation(connectionInfo.Username))
                {
                    SetExtendedProperty("DisableCredentialsDelegation", true);
                }
                SetExtendedProperty("RedirectedAuthentication", true);
            }
            
            return true;
        }

        public override bool Fullscreen
        {
            get => base.Fullscreen;
            protected set
            {
                base.Fullscreen = value;
                DoResizeClient();
            }
        }

        protected override void Resize(object sender, EventArgs e)
        {
            if (_frmMain == null) return;

            // Skip resize entirely when minimized or minimizing
            if (_frmMain.WindowState == FormWindowState.Minimized) return;

            Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                $"Resize() called - WindowState={_frmMain.WindowState}, LastWindowState={LastWindowState}");

            // Update control size during resize to keep UI synchronized
            // Actual RDP session resize is deferred to ResizeEnd() to prevent flickering
            // sysprep fork: not for FitToWindow with AutomaticResize - re-laying out the control on
            // every mouse move while dragging made it flicker; it is fitted once on ResizeEnd instead
            if (!(InterfaceControl?.Info?.Resolution == RDPResolutions.FitToWindow && InterfaceControl.Info.AutomaticResize))
                DoResizeControl();

            // Only resize RDP session on window state changes (Maximize/Restore)
            // Manual drag-resizing will be handled by ResizeEnd()
            if (LastWindowState != _frmMain.WindowState)
            {
                Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                    $"Resize() - Window state changed from {LastWindowState} to {_frmMain.WindowState}, calling DoResizeClient()");
                LastWindowState = _frmMain.WindowState;
                DoResizeClient();
                // sysprep fork: and once more when the layout has settled (the panel may still change after
                // the window state did); skipped if the session already has that size
                if (InterfaceControl?.Info?.Resolution == RDPResolutions.FitToWindow && InterfaceControl.Info.AutomaticResize)
                    ScheduleDebouncedResize();
            }
            else if (InterfaceControl?.Info?.Resolution == RDPResolutions.FitToWindow && InterfaceControl.Info.AutomaticResize)
            {
                // sysprep fork: the panel also changes size without the main window being resized (splitter
                // dragged, a panel shown or hidden, window snapped) - ResizeEnd never comes then
                ScheduleDebouncedResize();
            }
            else
            {
                Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                    $"Resize() - Window state unchanged ({_frmMain.WindowState}), deferring to ResizeEnd()");
            }
        }

        protected override void ResizeEnd(object sender, EventArgs e)
        {
            if (_frmMain == null) return;

            // Skip resize when minimized
            if (_frmMain.WindowState == FormWindowState.Minimized) return;

            Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                $"ResizeEnd() called - WindowState={_frmMain.WindowState}");

            // Update window state tracking
            LastWindowState = _frmMain.WindowState;

            // Update control size immediately (no flicker)
            DoResizeControl();

            // Debounce the RDP session resize to reduce flickering
            ScheduleDebouncedResize();
        }

        private void ScheduleDebouncedResize()
        {
            if (InterfaceControl == null) return;

            // Store the pending size
            _pendingResizeSize = InterfaceControl.Size;
            _hasPendingResize = true;

            // Reset the timer (this delays the resize if called repeatedly)
            _resizeDebounceTimer?.Stop();
            _resizeDebounceTimer?.Start();

            Runtime.MessageCollector?.AddMessage(MessageClass.DebugMsg,
                $"Resize debounced - will resize to {_pendingResizeSize.Width}x{_pendingResizeSize.Height} after 300ms");
        }

        private void ResizeDebounceTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            if (!_hasPendingResize) return;

            // Check if controls are still valid (not disposed during shutdown)
            if (Control == null || Control.IsDisposed || InterfaceControl == null || InterfaceControl.IsDisposed)
            {
                _hasPendingResize = false;
                return;
            }

            // Guard against the window handle not yet being created or already destroyed
            if (!InterfaceControl.IsHandleCreated)
            {
                _hasPendingResize = false;
                return;
            }

            _hasPendingResize = false;

            Runtime.MessageCollector?.AddMessage(MessageClass.DebugMsg,
                $"Debounce timer fired - executing delayed resize to {_pendingResizeSize.Width}x{_pendingResizeSize.Height}");

            // Marshal to the UI thread because DoResizeClient() accesses WinForms and COM objects.
            // Wrap in try/catch: even after the guards above, there is a disposal race between
            // this timer thread and the UI thread that can cause ObjectDisposedException or
            // InvalidOperationException from BeginInvoke.
            try
            {
                if (InterfaceControl.InvokeRequired)
                {
                    InterfaceControl.BeginInvoke(new Action(ApplyDebouncedResize));
                }
                else
                {
                    ApplyDebouncedResize();
                }
            }
            catch (ObjectDisposedException ex)
            {
                Runtime.MessageCollector?.AddMessage(MessageClass.DebugMsg,
                    $"ResizeDebounceTimer_Elapsed: control disposed during BeginInvoke ({ex.GetType().Name})");
            }
            catch (InvalidOperationException ex)
            {
                Runtime.MessageCollector?.AddMessage(MessageClass.DebugMsg,
                    $"ResizeDebounceTimer_Elapsed: control handle unavailable during BeginInvoke ({ex.GetType().Name})");
            }
        }

        // sysprep fork: not while the mouse button is still down (a splitter or window edge held still for a
        // moment) - the session would be resized in the middle of the drag
        private void ApplyDebouncedResize()
        {
            if (InterfaceControl == null || InterfaceControl.IsDisposed) return;
            if ((System.Windows.Forms.Control.MouseButtons & MouseButtons.Left) != 0)
            {
                ScheduleDebouncedResize();
                return;
            }
            DoResizeClient();
        }

        private void InterfaceControl_VisibleChanged(object sender, EventArgs e)
        {
            if (InterfaceControl is { Visible: true, IsDisposed: false } &&
                InterfaceControl.Info?.Resolution == RDPResolutions.FitToWindow && InterfaceControl.Info.AutomaticResize)
                ScheduleDebouncedResize();
        }

        private void ResizeCheckTimer_Tick(object sender, EventArgs e)
        {
            _resizeCheckTimer.Stop();
            if (!loginComplete || _requestedSize.IsEmpty || InterfaceControl == null || InterfaceControl.IsDisposed) return;

            if (_sessionSize == _requestedSize)
            {
                _requestedSize = Size.Empty;
                return;
            }

            if (_requestAttempts >= MaxResizeAttempts)
            {
                if (!_sizeReportSeen)
                {
                    // the client never reports a size: from now on a request counts as done, instead of
                    // asking the server three times on every resize
                    _sessionSize = _requestedSize;
                    _noSizeReports = true;
                }
                else
                {
                    Runtime.MessageCollector.AddMessage(MessageClass.WarningMsg,
                        $"The session of '{connectionInfo.Hostname}' stays at {_sessionSize.Width}x{_sessionSize.Height} - the server did not take {_requestedSize.Width}x{_requestedSize.Height} after {_requestAttempts} attempts.", true);
                }
                _requestedSize = Size.Empty;
                return;
            }

            Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                $"Session of '{connectionInfo.Hostname}' is {_sessionSize.Width}x{_sessionSize.Height} instead of {_requestedSize.Width}x{_requestedSize.Height} - asking again");
            DoResizeClient(true);
        }

        protected override void OnRemoteDesktopSizeChanged(Size size)
        {
            base.OnRemoteDesktopSizeChanged(size);
            _sizeReportSeen = true;
            _sessionSize = size;
            if (InterfaceControl?.Info?.Resolution == RDPResolutions.FitToWindow && InterfaceControl.Info.AutomaticResize &&
                Control is { IsDisposed: false })
                FitControlToPanel();

            // the control repaints itself now and once more when the server has sent the desktop at its new
            // size - a strip at the edge stayed black after a resize until the next one
            RedrawRdpControl();
            _redrawAfterResizeTimer?.Stop();
            _redrawAfterResizeTimer?.Start();
        }

        private Timer _redrawAfterResizeTimer;

        private void RedrawAfterResizeTimer_Tick(object sender, EventArgs e)
        {
            _redrawAfterResizeTimer.Stop();
            RedrawRdpControl();
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            // When display settings change (e.g., outer RDP session reconnects with a different
            // resolution/viewport), schedule a debounced resize so the inner RDP session is
            // updated to match the new panel dimensions once the display has settled.
            // SystemEvents.DisplaySettingsChanged can fire on a non-UI thread, so marshal
            // ScheduleDebouncedResize() back to the UI thread before touching UI state.
            if (!loginComplete) return;
            if (InterfaceControl == null || InterfaceControl.IsDisposed) return;

            if (InterfaceControl.InvokeRequired)
            {
                InterfaceControl.BeginInvoke(new Action(ScheduleDebouncedResize));
            }
            else
            {
                ScheduleDebouncedResize();
            }
        }

        protected override AxHost CreateActiveXRdpClientControl()
        {
            return new AxMsRdpClient8NotSafeForScripting();
        }

        private void DoResizeClient() => DoResizeClient(false);

        // askAgain: the check found the session not at the size requested last - send it once more
        private void DoResizeClient(bool askAgain)
        {
            if (!loginComplete)
            {
                Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                    $"Resize skipped for '{connectionInfo.Hostname}': Login not complete");
                return;
            }

            if (!InterfaceControl.Info.AutomaticResize)
            {
                Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                    $"Resize skipped for '{connectionInfo.Hostname}': AutomaticResize is disabled");
                return;
            }

            // sysprep fork: FitToWindow follows the window again, as it did in 1.76 - now through
            // UpdateSessionDisplaySettings (RDP client 9+), so the session is resized in place instead
            // of reconnecting. The SmartSize resolution only scales the picture client-side and needs
            // no session resize. (FitToWindow with AutomaticResize switches SmartSizing on itself, to
            // scale the picture while the window is being dragged - see RdpProtocol.SetResolution.)
            if (InterfaceControl.Info.Resolution != RDPResolutions.Fullscreen &&
                InterfaceControl.Info.Resolution != RDPResolutions.FitToWindow)
            {
                Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                    $"Resize skipped for '{connectionInfo.Hostname}': Resolution is {InterfaceControl.Info.Resolution} (only Fullscreen and FitToWindow support dynamic resize)");
                return;
            }

            Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                $"Resizing RDP connection to host '{connectionInfo.Hostname}'");

            try
            {
                // Use InterfaceControl.Size instead of Control.Size because Control may be docked
                // and not reflect the actual available space
                // sysprep fork: FitToWindow gets the panel's client area inside its padding (the connection frame)
                bool fitToWindow = InterfaceControl.Info.Resolution == RDPResolutions.FitToWindow;
                Size size = Fullscreen
                    ? Screen.FromControl(Control).Bounds.Size
                    : fitToWindow
                        ? new Size(InterfaceControl.ClientSize.Width - InterfaceControl.Padding.Horizontal,
                                   InterfaceControl.ClientSize.Height - InterfaceControl.Padding.Vertical)
                        : InterfaceControl.Size;

                // sysprep fork: no resize while the tab is hidden or collapsed (e.g. minimized into the auto-hide
                // strip) - the session would shrink to the minimum and rearrange the desktop icons
                if (fitToWindow && (!InterfaceControl.Visible || size.Width < 200 || size.Height < 200))
                {
                    Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                        $"Resize skipped for '{connectionInfo.Hostname}': panel hidden or smaller than 200 px");
                    return;
                }

                // sysprep fork: the session accepts 200 to 8192 pixels per side; outside of that the call
                // fails (a narrow panel next to a wide tree) and would end in a reconnect. An even width
                // avoids the client rounding it and scaling the picture by one pixel.
                size = new Size(Math.Clamp(size.Width, 200, 8192) & ~1, Math.Clamp(size.Height, 200, 8192));

                // sysprep fork: the size the session already has, or the one just asked for and not yet
                // checked (window state change and ResizeEnd often both arrive), would only make the server
                // rebuild the desktop once more
                if (size == _sessionSize)
                {
                    _requestedSize = Size.Empty;
                    _resizeCheckTimer?.Stop();
                    Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                        $"Resize skipped for '{connectionInfo.Hostname}': session already has {size.Width}x{size.Height}");
                    return;
                }
                if (size == _requestedSize && !askAgain)
                {
                    Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                        $"Resize skipped for '{connectionInfo.Hostname}': {size.Width}x{size.Height} already requested");
                    return;
                }

                Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                    $"Calling UpdateSessionDisplaySettings({size.Width}, {size.Height}) for '{connectionInfo.Hostname}' (Control.Size={Control.Size}, InterfaceControl.Size={InterfaceControl.Size})");

                _requestAttempts = size == _requestedSize ? _requestAttempts + 1 : 1;
                _requestedSize = size;
                UpdateSessionDisplaySettings((uint)size.Width, (uint)size.Height);
                _resizeCheckTimer?.Stop();
                if (_noSizeReports)
                {
                    _sessionSize = size;
                    _requestedSize = Size.Empty;
                }
                else
                {
                    _resizeCheckTimer?.Start();
                }

                // sysprep fork: the control may refuse to become smaller than the session until the
                // session itself has been resized - fit it to the panel once more afterwards
                if (fitToWindow)
                    FitControlToPanel();

                Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                    $"Successfully resized RDP session for '{connectionInfo.Hostname}' to {size.Width}x{size.Height}");
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddExceptionMessage(
                    string.Format(Language.ChangeConnectionResolutionError, connectionInfo.Hostname),
                    ex, MessageClass.WarningMsg, false);
            }
        }

        private bool DoResizeControl()
        {
            if (Control == null || InterfaceControl == null) return false;

            // Check if controls are being disposed during shutdown
            if (Control.IsDisposed || InterfaceControl.IsDisposed) return false;

            // FitToWindow: control is undocked at a fixed size with scrollbars; don't touch it.
            // sysprep fork: unless AutomaticResize is on - then the session follows the window
            // (DoResizeClient), and the control has to follow it too or the resized session stays
            // inside the old, larger control with scrollbars.
            if (InterfaceControl.Info.Resolution == RDPResolutions.FitToWindow && !InterfaceControl.Info.AutomaticResize)
                return false;

            if (InterfaceControl.Info.Resolution == RDPResolutions.FitToWindow)
                return FitControlToPanel();

            Runtime.MessageCollector?.AddMessage(MessageClass.DebugMsg,
                $"DoResizeControl - Before: Control.Size={Control.Size}, InterfaceControl.Size={InterfaceControl.Size}, Control.Dock={Control.Dock}");

            // If control is docked, we need to temporarily undock it, resize it, then redock it
            // because WinForms ignores Size assignments on docked controls
            bool wasDocked = Control.Dock == DockStyle.Fill;

            if (wasDocked)
            {
                Control.Dock = DockStyle.None;
            }

            Control.Location = InterfaceControl.Location;

            if (Control.Size == InterfaceControl.Size || InterfaceControl.Size == Size.Empty)
            {
                // Restore docking if we changed it
                if (wasDocked)
                {
                    Control.Dock = DockStyle.Fill;
                }

                Runtime.MessageCollector?.AddMessage(MessageClass.DebugMsg,
                    $"DoResizeControl - Skipped: Sizes already match or InterfaceControl.Size is empty");
                return false;
            }

            Control.Size = InterfaceControl.Size;

            // Restore docking
            if (wasDocked)
            {
                Control.Dock = DockStyle.Fill;
            }

            Runtime.MessageCollector?.AddMessage(MessageClass.DebugMsg,
                $"DoResizeControl - After: Control.Size={Control.Size}, Control.Dock={Control.Dock}");

            return true;
        }

        // sysprep fork: FitToWindow with AutomaticResize - the control fills the panel's client area
        // (inside its padding, the connection frame), with no scroll area of the size at connect time
        // left over. Positioned in the panel's own coordinates, not at the panel's location in its parent.
        private bool FitControlToPanel()
        {
            if (InterfaceControl.AutoScroll || InterfaceControl.AutoScrollMinSize != Size.Empty)
            {
                InterfaceControl.AutoScrollMinSize = Size.Empty;
                InterfaceControl.AutoScroll = false;
            }

            Padding padding = InterfaceControl.Padding;
            Rectangle target = new(padding.Left, padding.Top,
                Math.Max(1, InterfaceControl.ClientSize.Width - padding.Horizontal),
                Math.Max(1, InterfaceControl.ClientSize.Height - padding.Vertical));
            if (Control.Bounds == target) return false;

            Control.Dock = DockStyle.None;
            Control.Bounds = target;
            return true;
        }

        // sysprep fork: a reconnect after a disconnect starts at the size of the first connect - the size
        // sent last no longer applies, and the session is fitted to the panel again once logged in
        protected override void OnSessionDisconnected()
        {
            base.OnSessionDisconnected();
            _sessionSize = Size.Empty;
            _requestedSize = Size.Empty;
            _resizeCheckTimer?.Stop();
        }

        // sysprep fork: after every logon (also the first one) the session is fitted to the panel - the window
        // or the panel may have changed size while the connection was being made, and a resize asked for
        // before the logon was complete was skipped
        protected override void OnSessionLoginComplete()
        {
            base.OnSessionLoginComplete();
            if (_sessionSize.IsEmpty)
            {
                try
                {
                    _sessionSize = new Size(RdpClient8.DesktopWidth, RdpClient8.DesktopHeight);
                }
                catch (Exception ex)
                {
                    Runtime.MessageCollector.AddMessage(MessageClass.DebugMsg,
                        $"Desktop size of '{connectionInfo?.Hostname}' not readable: {ex.Message}");
                }
            }
            if (InterfaceControl?.Info?.Resolution == RDPResolutions.FitToWindow && InterfaceControl.Info.AutomaticResize)
                ScheduleDebouncedResize();
        }

        protected virtual void UpdateSessionDisplaySettings(uint width, uint height)
        {
            // sysprep fork: without a resize in place (RDP client 8, or the newer call failed) the session is
            // reconnected with the new size, as 1.76 always did - the resolution follows the window either way
            string host = connectionInfo?.Hostname ?? "unknown";
            Runtime.MessageCollector?.AddMessage(MessageClass.InformationMsg,
                $"Resizing the session for '{host}' to {width}x{height} by reconnecting.", true);
            RdpClient8.Reconnect(width, height);
        }

        public override void Close()
        {
            // Unsubscribe from external/static events to prevent memory leaks
            _frmMain.ResizeEnd -= ResizeEnd;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            if (InterfaceControl != null)
                InterfaceControl.VisibleChanged -= InterfaceControl_VisibleChanged;
            if (_resizeCheckTimer != null)
            {
                _resizeCheckTimer.Stop();
                _resizeCheckTimer.Tick -= ResizeCheckTimer_Tick;
                _resizeCheckTimer.Dispose();
                _resizeCheckTimer = null;
            }
            if (_redrawAfterResizeTimer != null)
            {
                _redrawAfterResizeTimer.Stop();
                _redrawAfterResizeTimer.Tick -= RedrawAfterResizeTimer_Tick;
                _redrawAfterResizeTimer.Dispose();
                _redrawAfterResizeTimer = null;
            }

            // Clean up debounce timer
            if (_resizeDebounceTimer != null)
            {
                _resizeDebounceTimer.Stop();
                _resizeDebounceTimer.Elapsed -= ResizeDebounceTimer_Elapsed;
                _resizeDebounceTimer.Dispose();
                _resizeDebounceTimer = null;
            }

            base.Close();
        }

    }
}
