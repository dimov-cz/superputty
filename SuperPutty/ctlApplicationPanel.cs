/*
 * Copyright (c) 2009 Jim Radford http://www.jimradford.com
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions: 
 * 
 * The above copyright notice and this permission notice shall be included in
 * all copies or substantial portions of the Software.
 * 
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
 * THE SOFTWARE.
 */

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using WeifenLuo.WinFormsUI.Docking;
using System.IO;
using log4net;
using System.Configuration;
using System.Collections.Generic;
using SuperPutty.Utils;
using System.Text;
using DarkModeForms;

namespace SuperPutty
{
    public delegate void PuttyClosedCallback(bool error);

    public class ApplicationPanel : System.Windows.Forms.Panel
    {
        #region Private Member Variables

        private static readonly ILog Log = LogManager.GetLogger(typeof(ApplicationPanel));

        private static bool RefocusOnVisChanged = Convert.ToBoolean(ConfigurationManager.AppSettings["SuperPuTTY.RefocusOnVisChanged"] ?? "True");
        private static bool LoopWaitForHandle = Convert.ToBoolean(ConfigurationManager.AppSettings["SuperPuTTY.LoopWaitForHandle"] ?? "True");
        private static int ClosePuttyWaitTimeMs = Convert.ToInt32(ConfigurationManager.AppSettings["SuperPuTTY.ClosePuttyWaitTimeMs"] ?? "100");
        private static string ActivatorTypeName = ConfigurationManager.AppSettings["SuperPuTTY.ActivatorTypeName"] ?? typeof(KeyEventWindowActivator).FullName;

        private Process m_Process;
        private bool m_Created = false;
        private IntPtr m_AppWin;
        private bool b_AppWinFinal = true;
        private System.ComponentModel.BackgroundWorker bgWinTracker;
        private List<IntPtr> m_hWinEventHooks = new List<IntPtr>();
        private List<NativeMethods.WinEventDelegate> lpfnWinEventProcs = new List<NativeMethods.WinEventDelegate>();
        private WindowActivator m_windowActivator = null;
        private SuperPutty.Data.ConnectionProtocol proto;
        // PuTTY thread this pane's input queue is attached to. ConEmu attaches all
        // child-GUI threads permanently to its UI thread and never detaches — proven
        // architecture for cross-process embedded windows. Detach would happen on
        // pane disposal only.
        private uint m_attachedPuttyTid;

        // Re-entrancy guard for ActivateContainingPane. SetForegroundWindow on the
        // active pane delivers WM_KILLFOCUS to the previously-active PuTTY HWND,
        // which fires EVENT_OBJECT_FOCUS on the other pane's hook, which would
        // recursively call ActivateContainingPane → parent.Show → ActiveDocumentChanged
        // → ReFocusPuTTY → SetForegroundWindow → loop. Block recursion during an
        // ongoing activation flow.
        [System.ThreadStatic]
        private static bool s_activationInProgress;

        internal PuttyClosedCallback m_CloseCallback;

        /// <summary>Set the name of the application executable to launch</summary>
        [Category("Data"), Description("The path/file to launch"), DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string ApplicationName { get; set; }

        [Category("Data"), Description("The parameters to pass to the application being launched"),
        DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string ApplicationParameters { get; set; }

        [Category("Data"), Description("The starting directory for the putty shell.  Relevant only to cygterm sessions"),
DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string ApplicationWorkingDirectory { get; set; }

        public IntPtr AppWindowHandle { get { return this.m_AppWin; } } 
        
        // Some windows need closed with WM_DESTROY others need closed with WM_CLOSE or they leave zombies
        public bool ApplicationCloseWithDestroy { get; set; }

        #endregion

        public ApplicationPanel(SuperPutty.Data.ConnectionProtocol proto)
        {
            this.ApplicationName = "";
            this.ApplicationParameters = "";
            this.ApplicationWorkingDirectory = "";
            this.proto = proto;
            this.bgWinTracker = new System.ComponentModel.BackgroundWorker();
            this.bgWinTracker.WorkerSupportsCancellation = true;

            this.Disposed += new EventHandler(ApplicationPanel_Disposed);
            SuperPuTTY.LayoutChanged += new EventHandler<Data.LayoutChangedEventArgs>(SuperPuTTY_LayoutChanged);

            // setup up the hook to watch for all EVENT_SYSTEM_FOREGROUND events system wide

            string typeName = string.IsNullOrEmpty(SuperPuTTY.Settings.WindowActivator) ? ActivatorTypeName : SuperPuTTY.Settings.WindowActivator;
            this.m_windowActivator = (WindowActivator)Activator.CreateInstance(Type.GetType(typeName));
            //this.m_windowActivator = new SetFGCombinedWindowActivator();
            SuperPuTTY.Settings.SettingsSaving += Settings_SettingsSaving;
            SuperPuTTY.WindowEvents.SystemSwitch += new EventHandler<GlobalWindowEventArgs>(OnSystemSwitch);
        }

        void Settings_SettingsSaving(object sender, CancelEventArgs e)
        {
            this.UpdateTitle();
        }

        void ApplicationPanel_Disposed(object sender, EventArgs e)
        {
            this.Disposed -= new EventHandler(ApplicationPanel_Disposed);
            SuperPuTTY.LayoutChanged -= new EventHandler<Data.LayoutChangedEventArgs>(SuperPuTTY_LayoutChanged);
            SuperPuTTY.Settings.SettingsSaving -= Settings_SettingsSaving;
            SuperPuTTY.WindowEvents.SystemSwitch -= new EventHandler<GlobalWindowEventArgs>(OnSystemSwitch);
            this.m_hWinEventHooks.ForEach(delegate(IntPtr hook) {
                NativeMethods.UnhookWinEvent(hook);
            });
            this.m_hWinEventHooks.Clear();
            this.lpfnWinEventProcs.Clear();
            DetachPuttyInputQueue();
        }

        // Permanently attach our UI thread's input queue to this pane's PuTTY
        // thread. ConEmu does the same — all child-GUI threads stay attached for
        // their lifetime. Cleared in Disposed.
        private void AttachPuttyInputQueue()
        {
            if (m_AppWin == IntPtr.Zero || m_attachedPuttyTid != 0) return;
            uint puttyTid = NativeMethods.GetWindowThreadProcessId(m_AppWin, out _);
            uint ourTid = NativeMethods.GetCurrentThreadId();
            if (puttyTid == 0 || puttyTid == ourTid) return;
            if (NativeMethods.AttachThreadInput(ourTid, puttyTid, true))
            {
                m_attachedPuttyTid = puttyTid;
            }
            else
            {
                Log.WarnFormat("AttachThreadInput({0}, {1}) failed", ourTid, puttyTid);
            }
        }

        // Synthesize an Alt down/up via SendInput, attributed to our process.
        // This satisfies Win32 "calling thread received last input" for the next
        // SetForegroundWindow call. Used as a fallback when SFW gets rejected.
        // Brief; the user might see a flicker of the menu bar on the previously-
        // foreground window but it's the cheapest reliable bypass.
        private static void SendAltNudge()
        {
            var inputs = new NativeMethods.INPUT[2];
            inputs[0].type = NativeMethods.INPUT_KEYBOARD;
            inputs[0].u.ki.wVk = NativeMethods.VK_F24;
            inputs[1].type = NativeMethods.INPUT_KEYBOARD;
            inputs[1].u.ki.wVk = NativeMethods.VK_F24;
            inputs[1].u.ki.dwFlags = NativeMethods.KEYEVENTF_KEYUP;
            try
            {
                NativeMethods.SendInput((uint)inputs.Length, inputs,
                    Marshal.SizeOf(typeof(NativeMethods.INPUT)));
            }
            catch (Exception ex) { Log.Warn("SendAltNudge failed", ex); }
        }

        // Cleanup the input queue attachment on disposal.
        private void DetachPuttyInputQueue()
        {
            if (m_attachedPuttyTid == 0) return;
            uint ourTid = NativeMethods.GetCurrentThreadId();
            try { NativeMethods.AttachThreadInput(ourTid, m_attachedPuttyTid, false); }
            catch (Exception ex) { Log.Warn("AttachThreadInput detach failed", ex); }
            m_attachedPuttyTid = 0;
        }

        void SuperPuTTY_LayoutChanged(object sender, Data.LayoutChangedEventArgs e)
        {
            // move 1x after we're done loading
            this.MoveWindow("LayoutChanged");
        }

        public void RefreshAppWindow()
        {
            this.MoveWindow("RefreshWindow");
        }

        private void MoveWindow(string src)
        {
            // if there is more than one screen and we're maximizing the window on the non-primary screen
            // and the non-primary screen has greater resolution than the primary, do an extra move window
            if (Screen.AllScreens.Length > 1 && SuperPuTTY.MainForm.WindowState == FormWindowState.Maximized)
            {
                Screen screen = Screen.FromControl(this);
                Screen primary = Screen.PrimaryScreen;
                int screenArea = screen.WorkingArea.Height * screen.WorkingArea.Width;
                int primaryArea = primary.WorkingArea.Height * primary.WorkingArea.Width;
                if (screen != primary && screenArea > primaryArea)
                {
                    this.MoveWindow("2ndScreenFix", 0, 1);
                }
            }
            MoveWindow(src, 0, 0);
        }

        private void MoveWindow(string src, int x, int y)
        {
            if (!SuperPuTTY.IsLayoutChanging)
            {
                bool success = NativeMethods.MoveWindow(m_AppWin, x, y, this.Width, this.Height, this.Visible);
                ApplyWindowFrameClip();
                if (Log.IsInfoEnabled)
                {
                    Log.InfoFormat("MoveWindow [{3,-15}{4,20}] w={0,4}, h={1,4}, visible={2}, success={5}, hnd={6}", this.Width, this.Height, this.Visible, src, this.Name, success, m_AppWin);
                }
            }
        }

        // Clip the embedded window's draw region so the leftover WS_DLGFRAME band
        // (which we can't restyle from outside the target process) is cropped out.
        // Region coords are window-local; the system clamps any output to this region.
        // The scrollbar sits inside the frame (between the frame and the client edge),
        // so it stays inside the clip and remains interactive. VNC/RDP skip this —
        // they keep their own client edge and we don't want to chop into it.
        private void ApplyWindowFrameClip()
        {
            if (m_AppWin == IntPtr.Zero) return;
            if (proto == SuperPutty.Data.ConnectionProtocol.VNC
                || proto == SuperPutty.Data.ConnectionProtocol.RDP) return;

            int fx = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXFIXEDFRAME);
            int fy = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYFIXEDFRAME);
            if (fx <= 0) fx = 3;
            if (fy <= 0) fy = 3;

            int w = this.Width;
            int h = this.Height;
            if (w <= 2 * fx || h <= 2 * fy) return;

            IntPtr hrgn = NativeMethods.CreateRectRgn(fx, fy, w - fx, h - fy);
            if (hrgn != IntPtr.Zero)
            {
                // SetWindowRgn takes ownership; no DeleteObject.
                NativeMethods.SetWindowRgn(m_AppWin, hrgn, true);
            }
        }

        public bool ReFocusPuTTY(string caller)
        {
            bool result = false;
            if (proto == Data.ConnectionProtocol.VNC ||
                proto == Data.ConnectionProtocol.RDP)
            {/* If we don't move the window on tab refocus, the contents will be offset depending on screen DPI */
                this.MoveWindow("RestoreTabSwitch");
            }
            if (this.ExternalProcessCaptured && NativeMethods.GetForegroundWindow() != this.m_AppWin)
            {
                settingForeground = true;
                result = NativeMethods.SetForegroundWindow(this.m_AppWin);
                if (!result)
                {
                    // Foreground-lock rejected us. Synthesize an Alt down/up via
                    // SendInput attributed to our process — that satisfies the
                    // "last input received" gate. Then retry. Used at startup
                    // when our process hasn't established itself as a legitimate
                    // foreground claimant yet.
                    SendAltNudge();
                    result = NativeMethods.SetForegroundWindow(this.m_AppWin);
                }
                if (result)
                    NativeMethods.InvalidateRect(this.m_AppWin, IntPtr.Zero, false);
                Log.InfoFormat("[{0}] ReFocusPuTTY - puttyTab={1}, caller={2}, result={3}", this.m_AppWin, this.Parent.Text, caller, result);

                ctlPuttyPanel parent = this.Parent as ctlPuttyPanel;
                if (parent != null && parent.DockPanel != null
                    && parent.DockState == DockState.Document
                    && parent.DockPanel.ActiveDocument != parent)
                {
                    try { parent.Activate(); }
                    catch (Exception ex) { Log.Warn("DockContent.Activate failed", ex); }
                }
            }

            return result;
        }

        // Process.MainWindowHandle filters by IsWindowVisible — under SW_HIDE
        // that filter discards our hidden top-level window and the property
        // returns IntPtr.Zero forever. Enumerate top-level windows ourselves
        // and pick the first one owned by our PID with no owner window.
        private static IntPtr FindTopLevelWindowOfProcess(uint pid)
        {
            IntPtr found = IntPtr.Zero;
            NativeMethods.EnumDelegate cb = (hwnd, lParam) =>
            {
                uint wpid;
                NativeMethods.GetWindowThreadProcessId(hwnd, out wpid);
                if (wpid != pid) return true;
                if (NativeMethods.GetWindow(hwnd, NativeMethods.GetWindowCmd.GW_OWNER) != IntPtr.Zero) return true;
                found = hwnd;
                return false;
            };
            NativeMethods.EnumDesktopWindows(IntPtr.Zero, cb, IntPtr.Zero);
            return found;
        }

        // Launch via CreateProcessW so we can set STARTUPINFO.dwX/dwY/wShowWindow.
        // .NET's ProcessStartInfo doesn't expose those fields, but they're the only
        // way to stop PuTTY from briefly showing its initial top-level window on
        // the desktop before we get a chance to SetParent it into the dock panel.
        private static Process StartHiddenOffscreen(string exePath, string args, string workingDir)
        {
            var si = new NativeMethods.STARTUPINFOW();
            si.cb = Marshal.SizeOf(si);
            si.dwFlags = NativeMethods.STARTF_USESHOWWINDOW | NativeMethods.STARTF_USEPOSITION;
            si.wShowWindow = NativeMethods.SW_HIDE_S;
            si.dwX = NativeMethods.OFFSCREEN_X;
            si.dwY = NativeMethods.OFFSCREEN_Y;

            // CreateProcessW needs a writable command-line buffer including argv[0].
            // Quote the exe path so spaces in "C:\Program Files\..." don't split.
            StringBuilder cmd = new StringBuilder();
            cmd.Append('"').Append(exePath).Append('"');
            if (!string.IsNullOrEmpty(args))
                cmd.Append(' ').Append(args);

            NativeMethods.PROCESS_INFORMATION pi;
            bool ok = NativeMethods.CreateProcessW(
                null,
                cmd,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                NativeMethods.CREATE_UNICODE_ENVIRONMENT,
                IntPtr.Zero,
                workingDir,
                ref si,
                out pi);
            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            // We don't need raw kernel handles — Process.GetProcessById opens its
            // own. Close them to avoid handle leaks (the OS only references-counts
            // the kernel object).
            NativeMethods.CloseHandle(pi.hThread);
            NativeMethods.CloseHandle(pi.hProcess);

            return Process.GetProcessById(pi.dwProcessId);
        }

        /// <summary>
        /// Wait for child process tree to reach final window state.
        /// Process can spawn children and end itself, so try to track it if needed
        ///  and return new process if needed
        /// </summary>
        /// <param name="prc">The first child process to start tracing on</param>
        private Process WaitForTargetProcess(Process prc)
        {
            // Wait for application to start and become idle
            if (proto != SuperPutty.Data.ConnectionProtocol.WINCMD &&
                proto != SuperPutty.Data.ConnectionProtocol.PS &&
                proto != SuperPutty.Data.ConnectionProtocol.WSL) /* Console applications don't respond to some GUI specific calls */
                prc.WaitForInputIdle();

            return prc;
        }

        private void AttachToWindow()
        {
            if (this.m_AppWin != IntPtr.Zero)
            {
                // DWM cloak covers the gap between ShowWindow(Maximize) and the
                // frame-strip / SetWindowPos / clip sequence below. STARTF_USESHOWWINDOW
                // is the primary no-flash mechanism (PuTTY stays SW_HIDE until we
                // ask for Maximize); cloak is the belt for the suspenders, hiding
                // the intermediate non-client repaint from DWM composition. Win8+;
                // on older Windows the call returns a failure HRESULT and is a no-op.
                int cloakOn = 1;
                NativeMethods.DwmSetWindowAttribute(m_AppWin, NativeMethods.DWMWA_CLOAK, ref cloakOn, sizeof(int));

                // Set the application as a child of the parent form
                NativeMethods.SetParent(m_AppWin, this.Handle);

                // Show it! (must be done before we set the windows visibility parameters below
                NativeMethods.ShowWindow(m_AppWin, NativeMethods.WindowShowStyle.Maximize);

                // set window parameters (how it's displayed)
                long lStyleOrig = NativeMethods.GetWindowLong(m_AppWin, NativeMethods.GWL_STYLE);
                long lStyle = lStyleOrig;
                lStyle &= ~NativeMethods.WS_BORDER;
                // PuTTY (reparented as a child) still carries WS_THICKFRAME from its
                // original WS_OVERLAPPEDWINDOW chrome — this is the wide gray sizing
                // border drawn around the client area. Strip just that; touching
                // WS_DLGFRAME/WS_CAPTION puts PuTTY into a different scrollbar code
                // path that leaves the scrollbar visually disabled. VNC/RDP keep their
                // own client edge.
                if (this.proto != SuperPutty.Data.ConnectionProtocol.VNC
                    && this.proto != SuperPutty.Data.ConnectionProtocol.RDP)
                {
                    lStyle &= ~NativeMethods.WS_THICKFRAME;
                }
                if (this.proto == SuperPutty.Data.ConnectionProtocol.VNC)
                    lStyle |= NativeMethods.WS_HSCROLL | NativeMethods.WS_VSCROLL;
                NativeMethods.SetWindowLong(m_AppWin, NativeMethods.GWL_STYLE, lStyle);

                // Force the window to recompute its non-client area so the stripped
                // sizing border actually disappears (style change alone won't trigger
                // NCCALCSIZE).
                NativeMethods.SetWindowPos(m_AppWin, IntPtr.Zero, 0, 0, 0, 0,
                    (int)(NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                          | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE
                          | NativeMethods.SWP_FRAMECHANGED));

                ApplyWindowFrameClip();

                // Window is now correctly placed inside the dock panel with its
                // final styles applied. Safe to let DWM composite it again.
                int cloakOff = 0;
                NativeMethods.DwmSetWindowAttribute(m_AppWin, NativeMethods.DWMWA_CLOAK, ref cloakOff, sizeof(int));

                NativeMethods.WinEventDelegate lpfnWinEventProc = new NativeMethods.WinEventDelegate(WinEventProc);
                this.lpfnWinEventProcs.Add(lpfnWinEventProc);
                uint eventType = (uint)NativeMethods.WinEvents.EVENT_OBJECT_NAMECHANGE;
                this.m_hWinEventHooks.Add(NativeMethods.SetWinEventHook(eventType, eventType, IntPtr.Zero, lpfnWinEventProc, (uint)m_Process.Id, 0, NativeMethods.WINEVENT_OUTOFCONTEXT));
                // Decision uses the original style: register the foreground hook only for
                // windows that never had WS_DLGFRAME (preserves pre-existing behavior).
                if ((lStyleOrig & NativeMethods.WS_DLGFRAME) == 0)
                {
                    eventType = (uint)NativeMethods.WinEvents.EVENT_SYSTEM_FOREGROUND;
                    this.m_hWinEventHooks.Add(NativeMethods.SetWinEventHook(eventType, eventType, IntPtr.Zero, lpfnWinEventProc, (uint)m_Process.Id, 0, NativeMethods.WINEVENT_OUTOFCONTEXT));
                }
                // EVENT_OBJECT_FOCUS is registered later (see ScheduleFocusHookRegistration).
                // It would otherwise fire during PuTTY's own internal init burst and any
                // NOTE: we used to ScheduleFocusHookRegistration() here for
                // EVENT_OBJECT_FOCUS + EVENT_SYSTEM_CAPTURESTART (so clicks into a
                // non-active pane's content area would activate that pane). With
                // the permanent input-queue attach (below) those hooks created a
                // cross-pane feedback loop: SetForegroundWindow on the active pane
                // emits WM_KILLFOCUS to the previously-active pane's HWND, fires
                // EVENT_OBJECT_FOCUS in that process, our hook runs, parent.Show()
                // flips active doc back — oscillation. Removed entirely. Result:
                // tab-strip clicks activate normally (via DockPanelSuite →
                // ActiveDocumentChanged), but clicks inside an inactive pane's
                // content don't switch tabs. Acceptable trade for stability.

                // Permanently attach our UI thread to this pane's PuTTY thread.
                // ConEmu uses the same technique for all embedded child GUIs and
                // never detaches — proven stable cross-process focus mechanism.
                AttachPuttyInputQueue();
            }
            else
            {
                Messenger.MessageBox("Process window not found!", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                try {
                    m_Process.Kill();
                } 
                catch (InvalidOperationException ex)
                {
                    Log.WarnFormat("no process window found to kill: {0}", ex.Message);
                }
                return;
            }
        }

        private int GetMaxWindowPoolingTime()
        {
            return this.proto == SuperPutty.Data.ConnectionProtocol.RDP ? 30 : 10;
        }

        private bool IsWindowAppliesForInherit(IntPtr hWnd)
        {
            switch (this.proto)
            {
                case SuperPutty.Data.ConnectionProtocol.RDP:
                    StringBuilder winTitleBuf = new StringBuilder(256);
                    int winTitleLen = NativeMethods.GetWindowText(hWnd, winTitleBuf, winTitleBuf.Capacity - 1);
                    Log.Info("IsWindowAppliesForInherit: Evaluating window " + winTitleBuf.ToString());
                    if (winTitleLen > 0 && (winTitleBuf.ToString().Contains(" - Remote Desktop Connection") || winTitleBuf.ToString().Contains("FreeRDP: ")))
                        return true;
                    return false;
                default:
                    return true;
            }
        }

        private void CreateVirtWindow()
        {
            Log.Info("Creating virtual window");
            IntPtr hWnd = NativeMethods.CreateWindowEx(NativeMethods.WS_EX_TRANSPARENT ,new StringBuilder("STATIC"), new StringBuilder(""), 0, 1, 1,
                        1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            m_AppWin = hWnd;
            if (hWnd == IntPtr.Zero)
                Log.Info("Failed to create virtual window");
        }

        private void bgWinTracker_DoWork(object sender, DoWorkEventArgs e)
        {
            while (true)
            {
                System.Threading.Thread.Sleep(1000);
                m_Process.Refresh();
                IntPtr hwnd = FindTopLevelWindowOfProcess((uint)m_Process.Id);
                if (this.IsWindowAppliesForInherit(hwnd))
                {
                    e.Result = hwnd;
                    break;
                }
            }
        }

        private void bgWinTracker_Done(
            object sender, RunWorkerCompletedEventArgs e)
        {
            if (e.Error != null || e.Cancelled)
                return;

            m_AppWin = (IntPtr)e.Result;
            Log.Info("Catched delayed window from caller bgWinTracker_Done");
            b_AppWinFinal = true;

            this.AttachToWindow();
            // Move the child so it's located over the parent
            this.MoveWindow("OnVisChanged");
            
            if (RefocusOnVisChanged && NativeMethods.GetForegroundWindow() != this.m_AppWin)
            {
                // Gate inside the delegate: by BeginInvoke run time DockPanelSuite
                // has settled which pane is the active document. Without this gate,
                // every pane's OnVisibleChanged queued an unconditional ReFocusPuTTY
                // — last one to fire won the SetForegroundWindow race, which was
                // not necessarily the dock-panel's actual ActiveDocument. Result:
                // focus randomly landed on a non-active pane at startup.
                this.BeginInvoke(new MethodInvoker(delegate
                {
                    ctlPuttyPanel pp = this.Parent as ctlPuttyPanel;
                    if (pp != null && pp.DockPanel != null && pp.DockPanel.ActiveDocument == pp)
                        this.ReFocusPuTTY("OnVisChanged");
                }));
            }
        }

        #region Focus Change Handling
        /*************************** Begin Hack to watch for windows focus change events **************************************
        * This is based on this form post:
        * http://social.msdn.microsoft.com/Forums/en-US/clr/thread/c04e343f-f2e7-469a-8a54-48ca84f78c28
        *
        * The idea is to watch for the EVENT_SYSTEM_FOREGROUND window, and when we see that from the putty terminal window
        * bring the superputty window to the foreground
         * 
         * Other hacks:
         * http://stackoverflow.com/questions/4867210/how-to-bring-a-window-foreground-using-c
         * http://stackoverflow.com/questions/46030/c-sharp-force-form-focus
        */

        bool settingForeground = false;
        bool isSwitchingViaAltTab = false;

        void OnSystemSwitch(object sender, GlobalWindowEventArgs e)
        {
            switch (e.eventType)
            {
                case (uint)NativeMethods.WinEvents.EVENT_SYSTEM_SWITCHSTART:
                    this.isSwitchingViaAltTab = true;
                    break;
                case (uint)NativeMethods.WinEvents.EVENT_SYSTEM_SWITCHEND:
                    this.isSwitchingViaAltTab = false;
                    break;
            }
        }

        void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (m_AppWin != hwnd)
                return;

            switch (eventType)
            {
                case (uint)NativeMethods.WinEvents.EVENT_OBJECT_NAMECHANGE:
                    UpdateTitle();
                    break;
                case (uint)NativeMethods.WinEvents.EVENT_SYSTEM_FOREGROUND:
                    UpdateForeground();
                    break;
                // EVENT_OBJECT_FOCUS / EVENT_SYSTEM_CAPTURESTART intentionally not
                // handled — see comment in AttachToWindow about feedback loops.
            }
        }

        // Defer EVENT_OBJECT_FOCUS registration past PuTTY's init burst. The hosted
        // process fires a flurry of focus changes while it sets up its UI, and any
        // user click landing in that window would otherwise produce a cascade of
        // pane activations and visible flicker. Once the grace period elapses the
        // process is settled and incoming focus events are real user-driven ones.
        private const int FocusHookDelayMs = 300;

        private void ScheduleFocusHookRegistration()
        {
            if (m_Process == null) return;
            var timer = new System.Windows.Forms.Timer { Interval = FocusHookDelayMs };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                timer.Dispose();
                if (this.IsDisposed) return;
                if (m_Process == null || m_Process.HasExited) return;
                if (m_AppWin == IntPtr.Zero) return;
                var lpfn = new NativeMethods.WinEventDelegate(WinEventProc);
                this.lpfnWinEventProcs.Add(lpfn);
                uint et = (uint)NativeMethods.WinEvents.EVENT_OBJECT_FOCUS;
                this.m_hWinEventHooks.Add(NativeMethods.SetWinEventHook(
                    et, et, IntPtr.Zero, lpfn, (uint)m_Process.Id, 0,
                    NativeMethods.WINEVENT_OUTOFCONTEXT));
            };
            timer.Start();
        }

        // Promote the containing pane to ActiveDocument when the embedded HWND
        // gains focus. Click on a tab is already handled by DockPanelSuite, but
        // a click into a non-active pane's content area sends focus straight to
        // the reparented HWND, bypassing dock-panel focus tracking — without
        // this, the pane stays visually unselected even though typing goes to it.
        private void ActivateContainingPane()
        {
            // Re-entrancy guard: SetForegroundWindow during an activation flow
            // delivers WM_KILLFOCUS / WM_SETFOCUS on other PuTTYs, firing their
            // EVENT_OBJECT_FOCUS / EVENT_SYSTEM_CAPTURESTART hooks. Without this
            // guard those events recursively call ActivateContainingPane → Show →
            // ActiveDocumentChanged → ReFocusPuTTY → SetForegroundWindow → loop.
            if (s_activationInProgress) return;

            ctlPuttyPanel parent = this.Parent as ctlPuttyPanel;
            if (parent == null || parent.DockPanel == null) return;
            if (parent.DockState != DockState.Document) return;
            if (parent.DockPanel.ActiveDocument == parent) return;

            MethodInvoker doShow = () =>
            {
                s_activationInProgress = true;
                try { parent.Show(); }
                finally { s_activationInProgress = false; }
            };
            // WinEvent OUTOFCONTEXT callbacks arrive on a worker thread; Show needs UI.
            if (parent.InvokeRequired) parent.BeginInvoke(doShow);
            else doShow();
        }

        void UpdateForeground()
        {
            // if we got the EVENT_SYSTEM_FOREGROUND, and the hwnd is the putty terminal hwnd (m_AppWin)
            // then bring the supperputty window to the foreground
            Log.DebugFormat("[{0}] HandlingForegroundEvent: settingFG={1}", m_AppWin, settingForeground);
            if (settingForeground)
            {
                settingForeground = false;
                return;
            }


            // This is the easiest way I found to get the superputty window to be brought to the top
            // if you leave TopMost = true; then the window will always be on top.
            if (this.TopLevelControl != null)
            {
                Form form = SuperPuTTY.MainForm;
                if (form.WindowState == FormWindowState.Minimized)
                {
                    return;
                }

                DesktopWindow window = DesktopWindow.GetFirstDesktopWindow();
                this.m_windowActivator.ActivateForm(form, window, m_AppWin);

                // focus back to putty via setting active dock panel
                ctlPuttyPanel parent = (ctlPuttyPanel)this.Parent;
                if (parent != null && parent.DockPanel != null)
                {
                    if (parent.DockPanel.ActiveDocument != parent && parent.DockState == DockState.Document)
                    {
                        string activeDoc = parent.DockPanel.ActiveDocument != null
                            ? ((ToolWindow)parent.DockPanel.ActiveDocument).Text : "?";
                        Log.InfoFormat("[{0}] Setting Active Document: {1} -> {2}", m_AppWin, activeDoc, parent.Text);
                        parent.Show();
                    }
                    else
                    {
                        // give focus back
                        this.ReFocusPuTTY("WinEventProc-FG, AltTab=" + isSwitchingViaAltTab);
                    }
                }
            }
        }

        private void UpdateTitle()
        {
            int length = NativeMethods.SendMessage(m_AppWin, NativeMethods.WM_GETTEXTLENGTH, 0, 0) + 1;
            StringBuilder sb = new StringBuilder(length + 1);
            NativeMethods.SendMessage(m_AppWin, NativeMethods.WM_GETTEXT, sb.Capacity, sb);
            string controlText = sb.ToString();
            string parentText = ((ctlPuttyPanel)this.Parent).TextOverride;

            switch ((SuperPutty.frmSuperPutty.TabTextBehavior)Enum.Parse(typeof(frmSuperPutty.TabTextBehavior), SuperPuTTY.Settings.TabTextBehavior))
            {
                case frmSuperPutty.TabTextBehavior.Static:
                    this.Parent.Text = parentText;
                    break;
                case frmSuperPutty.TabTextBehavior.Dynamic:
                    this.Parent.Text = controlText;
                    break;
                case frmSuperPutty.TabTextBehavior.Mixed:
                    this.Parent.Text = parentText + ": " + controlText;
                    break;
            }
        }

        public event EventHandler InnerApplicationFocused;

        void OnInnerApplicationFocused()
        {
            if (this.InnerApplicationFocused != null)
            {
                this.InnerApplicationFocused(this, EventArgs.Empty);
            }
        }

        /*************************** End Hack to watch for windows focus change events ***************************************/
        #endregion

        #region Base Overrides
       
        /// <summary>
        /// Force redraw of control when size changes
        /// </summary>
        /// <param name="e">Not used</param>
        protected override void OnSizeChanged(EventArgs e)
        {
            this.Invalidate();
            base.OnSizeChanged(e);
        }
       
        /// <summary>
        /// Create (start) the hosted application when the parent becomes visible
        /// </summary>
        /// <param name="e">Not used</param>
        protected override void OnVisibleChanged(EventArgs e)
        {           
            if (!m_Created && !String.IsNullOrEmpty(ApplicationName)) // only allow one instance of the child
            {
                m_Created = true;
                m_AppWin = IntPtr.Zero;
                try
                {
                    if (!File.Exists(ApplicationName))
                    {
                        Messenger.MessageBox(ApplicationName + " not found in configured path, please go to Tools->Settings and set the correct path", "Application Not Found", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                    // Spawn off-screen and hidden so PuTTY can't flash on the
                    // desktop in the gap between its WinMain CreateWindowEx and
                    // our SetParent. STARTUPINFO.dwX/dwY land via CW_USEDEFAULT
                    // before the first paint; STARTF_USESHOWWINDOW+SW_HIDE means
                    // PuTTY's own ShowWindow(nCmdShow) call is a no-op. The
                    // hosting AttachToWindow path explicitly ShowWindow(Maximize)
                    // after SetParent, so the window only becomes visible inside
                    // the dock panel.
                    string workDir = (!string.IsNullOrEmpty(this.ApplicationWorkingDirectory)
                                      && Directory.Exists(this.ApplicationWorkingDirectory))
                                     ? this.ApplicationWorkingDirectory
                                     : null;
                    m_Process = StartHiddenOffscreen(ApplicationName, ApplicationParameters, workDir);

                    m_Process.EnableRaisingEvents = true;
                    m_Process.Exited += delegate {
                        m_CloseCallback(true);
                    };

                    m_Process = this.WaitForTargetProcess(m_Process);
                    // Use our enumerator, not Process.MainWindowHandle — the
                    // window is born SW_HIDE so .NET's visibility-filtered
                    // property would always return IntPtr.Zero.
                    IntPtr initialHwnd = FindTopLevelWindowOfProcess((uint)m_Process.Id);
                    if (this.IsWindowAppliesForInherit(initialHwnd))
                    {
                        m_AppWin = initialHwnd;

                        if (IntPtr.Zero == m_AppWin)
                        {
                            int poolInterval = this.GetMaxWindowPoolingTime();
                            Log.WarnFormat("Unable to get handle for process on first try.{0}", LoopWaitForHandle ? "  Polling " + poolInterval + " s for handle." : "");
                            if (LoopWaitForHandle)
                            {
                                DateTime startTime = DateTime.Now;
                                while ((DateTime.Now - startTime).TotalSeconds < poolInterval)
                                {
                                    System.Threading.Thread.Sleep(50);

                                    IntPtr polled = FindTopLevelWindowOfProcess((uint)m_Process.Id);
                                    if (!this.IsWindowAppliesForInherit(polled))
                                        continue;
                                    m_AppWin = polled;
                                    if (IntPtr.Zero != m_AppWin)
                                    {
                                        Log.Info("Successfully found handle via polling " + (DateTime.Now - startTime).TotalMilliseconds + " ms");
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        b_AppWinFinal = false;
                        this.CreateVirtWindow();
                        bgWinTracker.DoWork += new DoWorkEventHandler(bgWinTracker_DoWork);
                        bgWinTracker.RunWorkerCompleted += new RunWorkerCompletedEventHandler(bgWinTracker_Done);
                        bgWinTracker.RunWorkerAsync();
                    }
                }
                catch (InvalidOperationException ex)
                {
                    /* Possible Causes:
                     * No file name was specified in the Process component's StartInfo.
                     * -or-
                     * The ProcessStartInfo.UseShellExecute member of the StartInfo property is true while ProcessStartInfo.RedirectStandardInput, 
                     * ProcessStartInfo.RedirectStandardOutput, or ProcessStartInfo.RedirectStandardError is true. 
                     */
                    Messenger.MessageBox(ex.Message, "Invalid Operation Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    throw;
                }
                catch (Win32Exception ex)
                {
                    /*
                     * Checks are elsewhere to ensure these don't occur, but incase they do we're gonna bail with a nasty exception
                     * which will hopefully send users kicking and screaming at me to fix this (And hopefully they will include a 
                     * stacktrace!)
                     */
                    if (ex.NativeErrorCode == NativeMethods.ERROR_ACCESS_DENIED)
                    {
                        throw;
                    }
                    else if (ex.NativeErrorCode == NativeMethods.ERROR_FILE_NOT_FOUND)
                    {
                        throw;
                    }
                }

                // Read title directly from HWND — Process.MainWindowTitle goes
                // through the same visibility-filtered MainWindowHandle path that
                // SW_HIDE breaks.
                string winTitle = string.Empty;
                if (this.m_AppWin != IntPtr.Zero)
                {
                    StringBuilder titleBuf = new StringBuilder(256);
                    NativeMethods.GetWindowText(this.m_AppWin, titleBuf, titleBuf.Capacity - 1);
                    winTitle = titleBuf.ToString();
                }
                if (SuperPuTTY.PuTTYAppName + " Command Line Error" == winTitle)
                {
                    // dont' try to capture or manipulate the window
                    Log.WarnFormat("Error while creating putty session: title={0}, handle={1}.  Abort capture window", winTitle, this.m_AppWin);
                    Messenger.MessageBox("Could not start putty session: Arguments passed to commandline are invalid.", "PuTTY command line error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    this.m_AppWin = IntPtr.Zero;
                }
                
                this.AttachToWindow();
            }

            if (this.Visible && this.m_Created && this.b_AppWinFinal && this.ExternalProcessCaptured)
            {
                // Move the child so it's located over the parent
                this.MoveWindow("OnVisChanged");
                
                if (RefocusOnVisChanged && NativeMethods.GetForegroundWindow() != this.m_AppWin)
                {
                    // Gate inside the delegate: by BeginInvoke run time DockPanelSuite
                    // has settled which pane is the active document. Without this gate
                    // every pane's OnVisibleChanged queues an unconditional ReFocusPuTTY,
                    // they race, and the LAST one to fire (not necessarily the actual
                    // active doc) wins the SetForegroundWindow call — yanking focus
                    // away from the correct pane. This is the startup "focus briefly
                    // there then lost" root cause per agent trace.
                    this.BeginInvoke(new MethodInvoker(delegate
                    {
                        ctlPuttyPanel pp = this.Parent as ctlPuttyPanel;
                        if (pp != null && pp.DockPanel != null && pp.DockPanel.ActiveDocument == pp)
                            this.ReFocusPuTTY("OnVisChanged");
                    }));
                }
            }

            base.OnVisibleChanged(e);
        }

        
        /// <summary>
        /// Send a close message to the hosted application window when the parent is destroyed
        /// </summary>
        /// <param name="e"></param>
        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (this.ExternalProcessCaptured)
            {
                // Send WM_DESTROY instead of WM_CLOSE, so that the Client doesn't
                // ask in the Background whether the session shall be closed.
                // Otherwise an annoying beep is generated everytime a terminal session is closed.
                if (this.ApplicationCloseWithDestroy) {
                    NativeMethods.PostMessage(m_AppWin, NativeMethods.WM_DESTROY, 0, 0);
                } else {
                    NativeMethods.PostMessage(m_AppWin, NativeMethods.WM_CLOSE, 0, 0);
                }

                System.Threading.Thread.Sleep(ClosePuttyWaitTimeMs);

                m_AppWin = IntPtr.Zero;
                if (this.bgWinTracker.IsBusy == true)
                    this.bgWinTracker.CancelAsync();
            }

            base.OnHandleDestroyed(e);
        }

        /// <summary>
        /// Refresh the hosted applications window when the parent changes size
        /// </summary>
        /// <param name="e"></param>
        protected override void OnResize(EventArgs e)
        {
            // if valid
            if (ExternalProcessCaptured)
            {
                // if not minimizing && visible
                if (this.Height > 0 && this.Width > 0 && this.Visible)
                {
                    this.MoveWindow("OnResize");
                }
            }
            base.OnResize(e);
        }

        public bool ExternalProcessCaptured { get { return this.m_AppWin != IntPtr.Zero; } }

        #endregion    
    
    }

}
