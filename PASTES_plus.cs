// PASTES+ 안내
//
// Windows 트레이에서 사진을 모아 카카오톡이나 휴대폰 연결로 한 번에 보낸다.
// 기본 키: F2 복사한 사진 모으기, F3 캡처, F4 보내기, Shift+F4 비우기, F1이나 스페이스 두 번으로 대시보드. 키는 설정에서 바꿀 수 있다.
// C# 5, .NET Framework 4.x, 외부 라이브러리 없음. 고칠 때마다 VERSION을 올린다.
//
// [처음 읽을 순서]
// 시작: Main → RunGuardian(감시 프로세스) → 새 프로세스(-engine) → RunEngine → TrayApplicationContext
// 키:   HotKeyForm.HookCallback → HandleKeyDown(평소) 또는 HotKeyForm.WndProc(비상 모드)
// F2:   DirectClipboardAccumWorkflow → 저장 → 대기열
// F3:   StartSnipWorkflow → ClipboardSnipMonitorWorkflow → 저장 → 대기열
// F4:   SendBatchWorkflow → TryPrepareSend(보낼 사진 정하기) → SendKakaoBatch나 SendPhoneLinkBatch → FinishSendBatch(정리)
//
// [구획] 편집기에서 "#region 11"처럼 찾는다
// 시작과 입력  01 시작·종료  02 공용 상태  03 설정·성능  04 단축키
// 사진 모으기  05 F2  06 F3  07 스크린샷 원본  08 같은 캡처 거르기  09 클립보드 읽기  10 이미지 저장
// 보내기       11 F4 흐름과 결과  12 카카오톡  13 휴대폰 연결  14 창 확인·키 입력
// 대기열       15 편집·복원·삭제  16 저장·복구
// 화면         17 알림  18 트레이  19 대시보드  20 크게 보기  21 공용 요소  22 설명서  23 연습 모드
// 바탕         24 로그  25 Windows 선언
//
// [스레드]
// 트레이, 키보드 훅, 대시보드, 알림은 화면 스레드 하나에서 움직인다. 여기서 오래 기다리면 단축키가 멈춘다.
// F2, F3, F4는 저마다 새 STA 스레드에서 돈다. 저장과 미리보기는 작업 풀, 연습 창은 따로 만든 STA 스레드에서 돈다.
// 다른 스레드에서 화면을 바꿀 때는 Dash.Post, Notices.Post, RefreshTray를 쓴다.
//
// [함께 쓰는 상태]
// _isProcessing       작업 자리. F2, F3, F4, 비우기 가운데 하나만 얻는다. 얻은 쪽이 finally에서 돌려준다
// _accumLock          대기열, 저장 실패 표시, 복원 기록, 삭제 예약
// _dedupLock          같은 캡처를 거르는 기록. 함께 필요하면 _accumLock을 먼저 잡는다
// _persistLock        대기열 파일 쓰기. _accumLock과 겹쳐 잡지 않는다
// _snipCarryLock      F3가 다음 요청에 넘기는 값
// _escCancelRequested Esc를 눌렀음. 작업이 시작될 때 지우고 확인 지점마다 본다
//
// [지킬 것]
// 보낸 것으로 판단한 사진만 대기열에서 뺀다. 갔는지 모르면 남기고 알리며, 스스로 다시 보내지 않는다.
// 예외는 하나다. 파일 창이 [열기]에 반응하지 않으면 조건이 맞을 때 [열기]만 한 번 더 보낸다(SecondDialogOk).
// 보낼 창과 보낼 사진은 F4를 받을 때 정한다. 저장 중이거나 그사이 저장에 실패한 사진이 있으면 일부만 보내지 않고 모두 미룬다.
// 스크린샷 폴더의 원본은 대기열에 넣지 않는다. 사본을 만들어 넣는다.
// 읽지 못한 대기열 파일을 빈 목록으로 보지 않는다.
// 기다리는 시간, 키 입력 순서, 잠금 순서는 실제 PC에서 맞춘 값이다. 이유 없이 바꾸지 않는다.
// HandleProcessCorruptedStateExceptions와 SecurityCritical이 붙은 함수를 나누면 새 함수에도 붙인다.
//
// [빌드] build.bat을 실행하면 PASTES_plus.exe가 만들어진다(글꼴과 아이콘을 넣는다).

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Diagnostics;
using System.Security.Permissions;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Media;

namespace PASTES_plus
{
    static class Program
    {
        public const string VERSION = "V2.5";

        #region 01 프로그램 시작과 종료
        // 역할: 감시 프로세스와 엔진을 띄우고 끝낸다. 로그온할 때 자동 시작하는 등록도 여기 있다.
        // 시작점: Main
        // 주의: 감시 프로세스는 설정을 모두 읽지 않는다. 정상 종료는 EXIT_CODE_SAFE로 끝내야 다시 뜨지 않는다.

        static Program() {
            _appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PASTES_plus");
            try { if (!Directory.Exists(_appDataDir)) Directory.CreateDirectory(_appDataDir); } catch { }

            _logPath = Path.Combine(_appDataDir, "pastes_plus_log.txt");
            _settingsPath = Path.Combine(_appDataDir, "settings_plus.ini");
            _emergencyQueuePath = Path.Combine(_appDataDir, "emergency_queue.txt");

            _pastesTmpDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pastes_plus_tmp");
            try { if (!Directory.Exists(_pastesTmpDir)) Directory.CreateDirectory(_pastesTmpDir); } catch { }

            _lastInputKeyTick = Environment.TickCount - TYPING_GUARD_MS;   // 프로그램이 켜지자마자 두 번 스페이스가 듣게 한다
        }

        // -engine 인자가 있으면 엔진(실제 프로그램), 없으면 감시 프로세스로 시작한다
        [STAThread]
        static void Main(string[] args)
        {
            if (Environment.Version.Major < 4) {
                MessageBox.Show(".NET Framework 4.5 이상이 필요합니다.", "PASTES+", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            AppDomain.CurrentDomain.UnhandledException += (s, e) => {
                Log("FATAL: " + ((Exception)e.ExceptionObject).ToString());
                // 저장을 미뤄 둔 대기열 변경(방금 캡처한 사진)을 끝나기 전에 기록한다
                try { FlushPendingPersist(); } catch { }
                try { WriteCrashDump(Process.GetCurrentProcess().Handle, (uint)Process.GetCurrentProcess().Id); } catch { }
            };

            // 화면 스레드에서 난 예외로 프로그램이 끝나지 않게 한다. 두 모니터에서 F3 뒤 아이콘을 바꾸다 종료된 일이 있었다
            try {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => {
                    try { Log("UI ThreadException (absorbed): " + e.Exception.ToString()); } catch { }
                };
            } catch { }

            if (args.Length > 0 && args[0] == ENGINE_ARG) {
                RunEngine(args.Length > 1 && args[1] == RECOVERED_ARG);
            } else {
                RunGuardian();
            }
            Environment.Exit(Environment.ExitCode);
        }

        // 감시 프로세스. 엔진이 비정상 종료하면 다시 띄운다
        static void RunGuardian()
        {
            // 다른 PASTES를 끄는 일은 반드시 잠금을 얻은 뒤에 한다. 먼저 끄면 정상 실행 중인 프로그램을 죽이고 대기열을 잃는다
            bool ownsFamily = false;
            Mutex familyMutex = null;
            try {
                familyMutex = new Mutex(true, FAMILY_MUTEX_NAME, out ownsFamily);
                if (!ownsFamily) {
                    MessageBox.Show("PASTES+가 이미 실행 중입니다.", "PASTES+", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                // 혼자 남은 엔진은 MUTEX_ENGINE을 쥐고 있어 새 엔진이 뜨지 못한다
                KillAllSiblings();

                bool createdNew;
                using (Mutex gMutex = new Mutex(true, MUTEX_GUARDIAN, out createdNew))
                {
                    if (!createdNew) return;
                    if (ReadAutoStart()) RegisterStartup(); else UnregisterStartup();   // 끈 직후 종료해 등록이 남았으면 여기서 마저 지운다
                    Log("Guardian: plus Monitoring Active.");
                    int consecutiveCrashes = 0;
                    DateTime guardianStart = DateTime.Now;

                    while (true) {
                        // 같은 폴더의 PASTES_plus_update.exe를 찾아 바꿔 끼우는 기능은 넣지 않는다(2026-05 결정). 누구든 그 이름의 파일을 두면 실행되기 때문이다.
                        // 자동 업데이트를 만들려면 파일 해시나 Authenticode 서명을 먼저 확인해야 한다.

                        Process p = new Process();
                        p.StartInfo.FileName = Application.ExecutablePath;
                        p.StartInfo.Arguments = ENGINE_ARG + (consecutiveCrashes > 0 ? " " + RECOVERED_ARG : "");
                        p.StartInfo.UseShellExecute = false;
                        // 로그온 때 시작하면 작업 폴더가 System32일 수 있다
                        p.StartInfo.WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory;

                        Log("Guardian: Spawning Engine Instance...");
                        p.Start();
                        p.WaitForExit();

                        if (p.ExitCode == EXIT_CODE_SAFE) {
                            Log("Guardian: Engine exited safely.");
                            break;
                        }
                        // 로그오프하는 중에는 새 엔진이 창을 만들지 못해 0xC000026B로 계속 죽는다. 다시 띄우지 않는다
                        if (p.ExitCode == EXIT_CODE_LOGOFF) {
                            Log("Guardian: Session logoff/shutdown detected (0xC000026B) — stopping respawn.");
                            break;
                        }

                        consecutiveCrashes++;
                        Log(string.Format("Guardian: Anomaly (Exit: {0}). Crash count: {1}", p.ExitCode, consecutiveCrashes));
                        
                        if (consecutiveCrashes >= 5) {
                            if ((DateTime.Now - guardianStart).TotalHours > 24) {
                                Log("Guardian: 24h exceeded with sustained crashes. Shutting down.");
                                break;
                            }
                            Log("Guardian: Cooldown initiated.");
                            Thread.Sleep(15000);
                            consecutiveCrashes = 0;
                        } else {
                            Thread.Sleep(300 + consecutiveCrashes * 200);
                        }
                    }
                }
            } finally {
                if (ownsFamily && familyMutex != null) {
                    try { familyMutex.ReleaseMutex(); } catch { }
                    try { familyMutex.Dispose(); } catch { }
                }
            }
        }

        private static void KillAllSiblings() {
            int currentPid = Process.GetCurrentProcess().Id;
            foreach (string name in PASTES_FAMILY) {
                Process[] procs = Process.GetProcessesByName(name);
                foreach (Process p in procs) {
                    if (p.Id != currentPid) { try { p.Kill(); } catch { } }
                    p.Dispose();
                }
            }
        }

        // 감시 프로세스는 LoadSettings를 부르지 않으므로 자동 시작 줄만 직접 읽는다. 없거나 읽지 못하면 켜진 것으로 본다
        private static bool ReadAutoStart() {
            try { return !File.Exists(_settingsPath) || Array.IndexOf(File.ReadAllLines(_settingsPath), "AutoStart=0") < 0; }
            catch (Exception ex) { Log("ReadAutoStart: " + ex.Message); return true; }
        }

        // 로그온할 때 자동으로 시작하게 등록한다. 작업 스케줄러가 안 되면 Run에 넣는다. false = 둘 다 실패
        private static bool RegisterStartup() {
            // 이 exe는 일반 권한(app.manifest의 asInvoker)으로 실행된다. 그래서 작업 만들기가 거부되는 PC가 있고, 그때는 Run 등록으로 시작한다.

            // 예전 버전이 시작프로그램 폴더에 만든 바로 가기를 지운다
            try {
                string startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                foreach (string oldLink in Directory.GetFiles(startupFolder, "PASTES_*.lnk")) {
                    try { File.Delete(oldLink); } catch { }
                }
            } catch { }

            if (RegisterTaskScheduler()) {
                // 둘 다 등록되면 로그온 때 두 번 실행되어 "이미 실행 중" 안내가 뜬다
                try {
                    using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                               RUN_KEY, true)) {
                        if (key != null && key.GetValue(RUN_NAME) != null)
                            key.DeleteValue(RUN_NAME, false);
                    }
                } catch { }
                return true;
            }

            for (int i = 0; i < 3; i++) {
                try {
                    using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RUN_KEY, true))
                    {
                        if (key != null)
                        {
                            key.SetValue(RUN_NAME, "\"" + Application.ExecutablePath + "\"");
                            Log("Startup: Registry Run fallback registered (Task Scheduler unavailable).");
                            return true;
                        }
                    }
                } catch (Exception ex) {
                    Log("Startup Run fallback fail: " + ex.Message);
                    Thread.Sleep(500);
                }
            }
            return false;
        }

        // 자동 시작을 끈다. 등록된 곳을 모두 지운다. 돌려주는 값은 남은 문제의 안내문이고, 다 지웠으면 null
        private static string UnregisterStartup() {
            string bad = null;
            try {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RUN_KEY, true))
                    if (key != null) key.DeleteValue(RUN_NAME, false);
            } catch (Exception ex) { Log("Startup Run delete fail: " + ex.Message); bad = "보안 프로그램이 막았는지 확인해 주세요"; }
            int code = RunSchtasks("/Delete /TN \"" + AutoStartTask + "\" /F /HRESULT");
            Log("Startup: auto start off, task delete exit=0x" + code.ToString("X8"));
            // 0x80070002 = 그런 작업이 없음. 관리자 권한으로 만든 옛 작업은 지우지 못할 수 있다
            if (code != 0 && code != unchecked((int)0x80070002)) bad = "작업 스케줄러에서 PASTES_plus_AutoStart로 시작하는 작업을 관리자 권한으로 지워 주세요";
            return bad;
        }

        private static string AutoStartTask { get { return "PASTES_plus_AutoStart_" + Environment.UserName; } }

        // true = 등록됨. /RL HIGHEST 때문에 관리자 권한이 없으면 실패할 수 있다
        private static bool RegisterTaskScheduler() {
            int code = RunSchtasks(string.Format("/Create /TN \"{0}\" /TR \"\\\"{1}\\\"\" /SC ONLOGON /RL HIGHEST /F", AutoStartTask, Application.ExecutablePath));
            Log(code == 0 ? "Startup: Task Scheduler (HIGHEST/ONLOGON) registered." : "Startup: schtasks failed exit=" + code);
            return code == 0;
        }

        // 끝날 때까지 최대 8초 기다린다. 화면 스레드에서 부르지 않는다. 실행하지 못하거나 시간이 넘으면 -1
        private static int RunSchtasks(string args) {
            try {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi)) {
                    if (p.WaitForExit(8000)) return p.ExitCode;
                    try { p.Kill(); } catch { }
                    Log("Startup: schtasks timeout (>8s).");
                }
            } catch (Exception ex) { Log("Startup: Task Scheduler error: " + ex.Message); }
            return -1;
        }

        // 엔진의 시작 순서: 설정 → 대기열 복구 → 임시 사진 정리 → 트레이와 단축키. isRecovered = 비정상 종료 뒤 다시 뜬 것
        static void RunEngine(bool isRecovered)
        {
            bool createdNew = false;
            Mutex mutex = null;
            for (int i = 0; i < 3; i++) {
                try {
                    if (mutex != null && !createdNew) { try { mutex.Dispose(); } catch { } mutex = null; }
                    mutex = new Mutex(true, MUTEX_ENGINE, out createdNew);
                } catch { }
                if (createdNew) break;
                Thread.Sleep(500);
            }
            if (!createdNew) { if (mutex != null) { try { mutex.Dispose(); } catch { } } return; }

            using (mutex)
            {
                Log("Engine: PASTES+ " + VERSION);
                InitGdiPlus();
                Ui.LoadFonts();
                RestoreForegroundLock();

                LoadSettings();
                Task.Run(() => PurgeSnipOriginals());   // F3로 가져온 원본 가운데 12시간이 지난 것만 지운다

                // 단축키를 받기 전에 대기열을 되살려야 하므로 같은 스레드에서 끝낸다
                RecoverEmergencyQueue();
                
                // 한 시간 지난 임시 사진을 지운다. 대기열과 보관 목록에 있는 것은 남긴다
                Thread cleanupThread = new Thread(() => {
                    try {
                        if (Directory.Exists(_pastesTmpDir)) {
                            foreach (string p in StartupCleanupTargets(_pastesTmpDir, DateTime.Now.AddHours(-1))) SafeDeleteFile(p);
                        }
                    } catch { }
                });
                cleanupThread.IsBackground = true;
                cleanupThread.Start();
                
                // 성능 등급을 직접 고르지 않았으면 이 PC에 맞는 등급을 뒤에서 정한다
                if (!_profileExplicit) {
                    Thread envThread = new Thread(DetectEnvironment);
                    envThread.IsBackground = true;
                    envThread.Start();
                } else {
                    Log("Startup: Manual profile explicit. Bypassing CPU benchmarking (0ms Instant Boot).");
                }
                
                StartGuardianWatchdog();
                StartResourceMonitor();
                // 로그오프하거나 PC를 끌 때 먼저 정상 종료한다. 이 처리가 돌지 못해도 감시 프로세스가 EXIT_CODE_LOGOFF를 보고 멈춘다
                Microsoft.Win32.SystemEvents.SessionEnding += (se, ev) => {
                    try {
                        Log("SessionEnding: Windows logoff/shutdown — clean exit (no respawn).");
                        PrepareSafeExit();
                    } catch { }
                    try { Environment.Exit(EXIT_CODE_SAFE); } catch { }
                };
                Application.Run(new TrayApplicationContext(isRecovered));
                Environment.ExitCode = DesiredExitCode;
                ShutdownGdiPlus();
            }
        }

        // 로그오프와 트레이 [종료]가 함께 쓴다. 오류로 끝날 때는 부르지 않는다(감시 프로세스가 다시 띄워야 한다)
        private static void PrepareSafeExit() {
            IsShuttingDown = true;
            DesiredExitCode = EXIT_CODE_SAFE;
            try { FlushPendingPersist(); } catch { }
            try { PersistEmergencyQueue(); } catch { }
        }

        private static void InitGdiPlus() {
            try {
                var input = GdiplusStartupInput.Default();
                GdiplusStartup(out _gdipToken, ref input, IntPtr.Zero);
            } catch { }
        }

        private static void ShutdownGdiPlus() {
            try {
                if (_gdipToken != IntPtr.Zero) {
                    GdiplusShutdown(_gdipToken);
                    _gdipToken = IntPtr.Zero;
                }
            } catch { }
        }

        // 엔진 쪽에서도 감시 프로세스를 지켜본다. 8~12초마다 보고 없으면 다시 띄운다
        private static void StartGuardianWatchdog() {
            Thread watchdog = new Thread(() => {
                Random rnd = new Random();
                while (true) {
                    Thread.Sleep(rnd.Next(8000, 12000));
                    if (IsShuttingDown) break;
                    try {
                        bool exists = false;
                        try { using (Mutex m = Mutex.OpenExisting(MUTEX_GUARDIAN)) { exists = true; } }
                        catch (WaitHandleCannotBeOpenedException) { exists = false; }

                        if (!exists) {
                            if (IsShuttingDown) break;
                            Log("Watchdog: Guardian missing. Restoring...");
                            Process p = new Process();
                            p.StartInfo.FileName = Application.ExecutablePath;
                            p.StartInfo.UseShellExecute = true;
                            p.StartInfo.WindowStyle = ProcessWindowStyle.Hidden;
                            p.Start();
                        }
                    } catch (Exception ex) { Log("Watchdog Error: " + ex.Message); }
                }
            });
            watchdog.IsBackground = true;
            watchdog.Start();
        }

        private static void StartResourceMonitor() {
            Thread t = new Thread(() => {
                while (!IsShuttingDown) {
                    Thread.Sleep(1800000);   // 30분
                    try {
                        Process c = Process.GetCurrentProcess();
                        int gdi = GetGuiResources(c.Handle, 0);
                        int user = GetGuiResources(c.Handle, 1);
                        long mem = c.WorkingSet64 / (1024 * 1024);
                        c.Dispose();

                        Log(string.Format("Monitor: GDI={0}, User={1}, Mem={2}MB", gdi, user, mem));

                        if (gdi > 800 || mem > 300) {
                            GC.Collect(0, GCCollectionMode.Optimized);
                        }
                    } catch { }
                }
            });
            t.IsBackground = true; t.Start();
        }

        #endregion

        #region 02 공용 상태와 초기값
        // 역할: 여러 구획이 함께 쓰는 값. 한 화면만 쓰는 값은 그 클래스 안에 있다.
        // 주의: 선언 순서가 곧 초기화 순서다. 필요한 값은 뒤에 붙이고, 있는 줄의 순서는 바꾸지 않는다.

        private const string FAMILY_MUTEX_NAME = "Global\\PASTES_FAMILY_EXCLUSIVE_LOCK";

        private static readonly string[] PASTES_FAMILY = {
            "PASTES_Advanced", "PASTES_Advanced_Stable", "PASTES_Ultra_Resilience", "PASTES_LowSpec_Universal", "PASTES_Dispatch", "PASTES_United", "PASTES_plus"
        };
        private static readonly string MUTEX_GUARDIAN = "Local\\PASTES_PLUS_GUARDIAN_" + Environment.UserName;
        private static readonly string MUTEX_ENGINE = "Local\\PASTES_PLUS_ENGINE_" + Environment.UserName;
        public static volatile int DesiredExitCode = 0;
        public static volatile bool IsShuttingDown = false;
        private const string ENGINE_ARG = "-engine", RECOVERED_ARG = "-recovered";   // 감시 프로세스가 엔진을 띄울 때 쓰는 인수
        private const string RUN_KEY = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", RUN_NAME = "PASTES_plus";   // 자동 시작 등록(HKCU)
        public const int EXIT_CODE_SAFE = 0x5AFE;
        public const int EXIT_CODE_LOGOFF = unchecked((int)0xC000026B);   // STATUS_DLL_INIT_FAILED_LOGOFF: 로그오프 중에 창을 만들지 못해 끝남
        public static NotifyIcon MainTrayIcon;
        public static int TotalSuccess = 0;
        public static int TotalFail = 0;
        public static long TotalTimeMs = 0;
        public static System.Collections.Generic.List<string> HistoryLog = new System.Collections.Generic.List<string>();
        private static readonly object _historyLock = new object();
        public static bool IsWorkflowRunning = false;
        private static string _appDataDir;
        private static string _logPath;
        private static string _settingsPath;
        private static string _pastesTmpDir;
        private static string _emergencyQueuePath;
        private static readonly object _persistLock = new object();

        // 대기열. 읽거나 바꿀 때 _accumLock을 잡는다
        public static readonly System.Collections.Generic.List<string> _accumulatedImagePaths = new System.Collections.Generic.List<string>();
        public static readonly object _accumLock = new object();

        // 카카오톡 파일 창에 한 번에 넣을 수 있는 경로 길이와 대시보드 부담 때문에 둔 상한
        public const int MAX_QUEUE = 50;
        public const int UNDO_SECONDS = 60;                                  // 보낸·비운 묶음을 복원할 수 있는 시간. 모든 판정과 문구가 이 값을 쓴다
        private const int UNDO_DELETE_MS = (UNDO_SECONDS + 5) * 1000;       // 복원 시간이 끝난 뒤에 파일을 지운다
        // 마지막에 한 번에 지운 사진들. 앞에서부터 Index 자리에 넣으면 원래 순서가 된다. 전송하거나 비운 뒤에는 자리의 뜻이 없어 맨 뒤로 보낸다. _accumLock으로 지킨다
        private sealed class DeletedPhoto { public int Index; public string Path; }
        private static System.Collections.Generic.List<DeletedPhoto> _lastDeleted = new System.Collections.Generic.List<DeletedPhoto>();
        private static bool _lastBatchCleared;   // 직전 묶음이 비운 것인가(아니면 보낸 것)
        private static readonly object _logLock = new object();
        private static int _isProcessing = 0;

        public static bool IsPaused = false;
        public static System.Collections.Generic.List<string> _lastSentBatch = null;
        public static DateTime _lastSentAt = DateTime.MinValue;

        // 10장 이상은 1.5초 안에 한 번 더 눌러야 보낸다
        private static DateTime _lastF4ConfirmAt = DateTime.MinValue;
        private static string _lastF4ConfirmList = null;   // 그사이 목록이 바뀌면 다시 묻는다

        // Esc를 누르면 켜진다. 키는 원래 창에도 전달하고, 전송·캡처·F2가 다음 확인 지점에서 멈춘다
        public static volatile bool _escCancelRequested = false;
        public static bool UseJpeg = true;
        public static int _pendingSavesAtomic = 0;
        private static readonly System.Threading.SemaphoreSlim _saveSemaphore = new System.Threading.SemaphoreSlim(3, 3);
        public static uint ClipboardModifier = 0;
        public static uint ClipboardHotkey = 113;   // F2
        public static uint CurrentModifier = 0;
        public static uint CurrentHotkey = 114;   // F3
        public static uint SendModifier = 0;
        public static uint SendHotkey = 115;   // F4
        public static bool SoundEnabled = true;
        public static bool NotificationsEnabled = true;
        public static bool HookModeRegister = false;
        public static bool AutoStartEnabled = true;
        public static uint DashModifier = 0, DashHotkey = 0x70;   // 대시보드 여는 키. DashHotkey 0 = 끔
        public static bool DoubleSpaceDashboardEnabled = true;
        public static volatile bool _sandboxMode = false;
        public static SandboxForm _activeSandbox = null;
        private static DateTime _lastSpaceTime = DateTime.MinValue;
        public static volatile int _lastInputKeyTick = 0;   // 글자를 친 지 3초가 안 됐으면 두 번 스페이스를 받지 않는다
        private static bool _spaceReleased = true;   // 길게 누른 스페이스를 두 번으로 세지 않는다

        enum PerfProfile { Turbo, Standard, Conservative }
        private static PerfProfile _profile = PerfProfile.Conservative;
        private static bool _profileExplicit = false;

        private static IntPtr _gdipToken = IntPtr.Zero;

        // F3를 누를 때마다 1 늘린다. 진행 중인 감시는 번호가 달라진 것을 보고 다음 요청에 자리를 넘긴다
        private static int _snipGen = 0;

        private const int GATE_FREE = 0, GATE_WORK = 1, GATE_SNIP = 2;   // _isProcessing 값: 비어 있음, F2·F4·비우기, F3 감시
        private const int SNIP_POLL_MS = 10000;        // F3가 캡처를 기다리는 시간
        private const int SNIP_LAST_SCAN_MS = 9700;    // 이때부터는 폴더가 바뀌지 않았어도 다시 훑는다
        private const int SNIP_MIN_AGE_MS = 400;       // 이보다 빨리 나타난 사진은 앞 캡처의 것으로 본다
        private const int SNIP_OVERLAY_MS = 2500;      // 이 안에 다시 누르면 앞 캡처 창이 아직 열려 있다고 본다
        private const int FILE_SETTLE_MS = 80;         // 보안 프로그램이 새 파일을 검사하는 동안 비켜 주는 시간
        private const int CONFIRM_COUNT = 10, CONFIRM_MS = 1500;   // 이 장수부터는 이 시간 안에 한 번 더 눌러야 보낸다
        private const int TYPING_GUARD_MS = 3000;      // 글자를 친 뒤 이 시간 동안은 두 번 스페이스를 받지 않는다

        // 이 시간 안에 다시 누른 F3는 무시한다. Win+Shift+S가 두 번 들어가면 열린 캡처 창이 닫힌다(0.5초 안 이중 입력 35건이 모두 누락).
        // 0.6초로는 0.78~0.87초 간격의 재입력을 막지 못했다. 정상 캡처는 한 번에 2초쯤 걸린다.
        private const int F3_DEBOUNCE_MS = 1000;

        private static int _lastF3Tick = 0;
        private static int _f3Debounced = 0;
        private static DateTime _snipCarrySinceUtc = DateTime.MinValue;   // 캡처 전에 다음 F3로 넘어간 감시가 남긴 값: 폴더에서 새 파일로 볼 기준 시각
        private static uint _snipCarrySeq = 0;   // 같은 감시의 클립보드 순번 기준
        private static int _lastSnipInjectTick = 0;   // Win+Shift+S를 마지막으로 보낸 때
        private static int _snipCarryGen = 0;   // 남긴 값을 받을 요청 번호(남길 때의 최신 번호)
        private static int _snipGaveUpGen = 0;   // 자리를 얻지 못해 포기한 요청 번호 가운데 가장 큰 값
        private static readonly object _snipCarryLock = new object();

        private static int _snipCarryFromGen = 0;   // 값을 남긴 감시의 요청 번호
        private static readonly Guid FOLDERID_Screenshots = new Guid("b7bede81-df94-4682-a7d8-57a52620b86f");
        internal static string ScreenshotDirOverride = "";   // 설정 파일의 ScreenshotDir. 캡처 도구의 저장 위치를 바꾼 PC에서 쓴다

        // 스크린샷 폴더에서 가져온 원본의 기록(생성 시각|가져온 시각|경로). 여기 적힌 것만 12시간 뒤 지우므로 사용자가 직접 찍은 파일은 건드리지 않는다
        private static readonly object _snipOrigLock = new object();

        private static readonly TimeSpan SNIP_ORIGINAL_TTL = TimeSpan.FromHours(12);

        // 캡처 도구가 자동으로 지은 이름. 이름을 바꾼 파일은 지우지 않는다(2026-11-19 사용자 결정)
        private static readonly System.Text.RegularExpressions.Regex AutoShotName =
            new System.Text.RegularExpressions.Regex(@"^(스크린샷|Screenshot) \d{4}-\d{2}-\d{2} \d{6}( \(\d+\))?\.png$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // 이 프로그램이 만든 임시 파일 이름. 10장 확인에서 저장 전 이름과 저장된 이름(.png, .jpg)을 같은 사진으로 볼 때 쓴다
        private static readonly System.Text.RegularExpressions.Regex _appTmpName =
            new System.Text.RegularExpressions.Regex(@"^pastes_[a-z]+_[0-9a-f]{32}(\.(png|jpg))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        public static bool _successFlashActive = false;

        private static System.Windows.Forms.Timer _successFlashTimer;

        // 최근에 받은 사진의 픽셀 해시. 같은 캡처라도 클립보드와 폴더 파일은 바이트가 달라 픽셀로 비교한다.
        private const int DEDUP_RING = 8;

        // 대기열을 비운 뒤 15초 동안은 클립보드로 다시 들어온 같은 사진을 거른다. 캡처 도구가 캡처 8~13초 뒤에 앞 사진을 다시 쓰기 때문이다.
        // 폴더의 새 파일은 거르지 않는다. 같은 영역을 다시 캡처해 다른 방에 보낼 수 있어야 한다.
        private static readonly TimeSpan STALE_REWRITE_WINDOW = TimeSpan.FromSeconds(15);
        private class SigEntry { public string Sig; public DateTime AtUtc; public bool Cleared; }
        private static readonly System.Collections.Generic.List<SigEntry> _recentSigs = new System.Collections.Generic.List<SigEntry>();
        private static readonly object _dedupLock = new object();

#if PASTES_TEST
        // 시험 빌드(PASTES_TEST)에서 실제 클립보드와 키 입력을 대신하는 자리. 운영 빌드에는 들어가지 않는다
        internal static bool TestNoExternal = true;   // 기본값은 실제 클립보드와 키 입력을 막는다
#pragma warning disable 0649   // 시험 코드가 값을 넣는다
        internal static Func<bool> TestClipHasImage, TestClipOpen;
        internal static Func<byte[]> TestClipRead;
        internal static Func<int, uint> TestSendInput;   // 보낸 입력 수를 받아 접수된 수를 돌려준다
#pragma warning restore 0649
        internal static readonly System.Collections.Generic.List<string> TestBlocked = new System.Collections.Generic.List<string>();   // 막은 곳의 기록
#endif

        private static int _lastSuccessStep = 0;

        private static int _successStreak = 0;

        // 카카오톡은 프로세스 이름으로 찾는다. 26.8부터 Qt로 바뀌어 창 종류가 Qt6103QWindowIcon인데(2026-09-28 확인), 이 이름은 다른 Qt 프로그램도 쓰고 Qt 버전에 따라 달라진다.
        // 창 종류로 찾으면 다른 프로그램에 사진이 갈 수 있다.
        internal static string[] KakaoProcNames = new string[] { "KakaoTalk", "KakaoTalkUI" };

        // 대기열 저장을 0.5초 미뤄 연달아 바뀔 때 한 번만 쓴다. 끝날 때는 FlushPendingPersist가 바로 쓴다
        private static DateTime _lastPersistAt = DateTime.MinValue;

        private static volatile bool _persistDirty = false;
        private const int PERSIST_DEBOUNCE_MS = 500;
        private static System.Threading.Timer _persistDebounceTimer;

        private static readonly System.Collections.Generic.HashSet<string> _saveFailed = new System.Collections.Generic.HashSet<string>();   // 이번 전송을 시작한 뒤 저장에 실패한 자리(_accumLock)

        // 미뤄 둔 삭제의 주인 번호. 같은 파일을 다시 예약하면 번호가 바뀌어 앞의 삭제는 그 파일을 지우지 않는다(_accumLock)
        private static readonly System.Collections.Generic.Dictionary<string, long> _deleteOwner =
            new System.Collections.Generic.Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        private static long _deleteSeq = 0;
        private static readonly System.Collections.Generic.Dictionary<string, Size> _photoSizes = new System.Collections.Generic.Dictionary<string, Size>();   // 대시보드가 열 때 파일을 기다리지 않게 모을 때 적어 둔다

        // 먼저 복사한 목록이 늦게 쓰여 새 목록을 덮지 않도록 매기는 번호
        private static long _persistSeqTaken = 0, _persistSeqWritten = 0;

        // 시작할 때 읽지 못한 목록이 있으면 그 목록을 덮어쓰지 않고(_mainListUntrusted, _sessionUnread) 임시 사진 정리도 하지 않는다(_cleanupBlocked)
        private static bool _mainListUntrusted = false, _cleanupBlocked = false, _untrustedLogged = false;

        private static bool _sessionUnread = false;
        private static System.Collections.Generic.List<string> _sessionCarry = null;
        internal static string _recoveryNotice = null;
        private static bool _pulseLostFocus;   // 파일 창을 못 연 이유가 다른 창으로 바뀐 것인가

        private static DateTime _lastLogRotateCheck = DateTime.MinValue;

        private static bool _isFirstRun = false;
        private static int _sandboxOpen;

        #endregion

        #region 03 설정과 성능 선택
        // 역할: 설정 파일을 읽고 쓰며, 성능 등급과 설정 창을 맡는다.
        // 시작점: LoadSettings, SaveSettings, SettingsForm
        // 설정을 추가할 때: 02 기본값, ApplySettingsLines(없거나 잘못된 값이면 기본값 유지), SaveSettings, 쓰는 곳. 메뉴에서 바꾸면 18도
        // 주의: KakaoProcs는 설정 파일의 값이 02의 기본 목록을 통째로 대신한다. 기본 목록만 고치면 이미 쓰던 PC에는 적용되지 않는다.

        private static void LoadSettings() {
            if (File.Exists(_settingsPath)) { 
                try { 
                    string[] lines = null;
                    for (int n = 0; lines == null; n++) try { lines = File.ReadAllLines(_settingsPath); } catch (IOException) { if (n >= 4) throw; Thread.Sleep(100); }   // 백신 등이 잠깐 잡고 있을 때
                    bool dashSaved = ApplySettingsLines(lines);
                    if (!dashSaved && DashKeyConflicts()) DashHotkey = 0;   // 이미 F1을 다른 기능에 쓰던 PC에서는 꺼진 상태로 시작
                } catch (Exception ex) { Log("LoadSettings Error: " + ex.Message); } 
            } else {
                _isFirstRun = true;
            }
        }

        // 줄마다 값 하나. 모르는 이름은 건너뛴다. 돌려주는 값은 대시보드 키가 적혀 있었는가
        private static bool ApplySettingsLines(string[] lines) {
            bool dashSaved = false;
            foreach (string l in lines) {
                string[] s = l.Split('='); 
                if (s.Length < 2) continue; 
                if (s[0] == "ClipboardModifier") { uint _v; if (uint.TryParse(s[1], out _v)) ClipboardModifier = _v; }   // 읽지 못하면 기본값을 그대로 둔다
                else if (s[0] == "ClipboardKey") { uint _v; if (uint.TryParse(s[1], out _v) && _v != 0) ClipboardHotkey = _v; }   // 0이면 키가 듣지 않는다
                else if (s[0] == "Modifier") { uint _v; if (uint.TryParse(s[1], out _v)) CurrentModifier = _v; } 
                else if (s[0] == "Key") { uint _v; if (uint.TryParse(s[1], out _v) && _v != 0) CurrentHotkey = _v; } 
                else if (s[0] == "SendModifier") { uint _v; if (uint.TryParse(s[1], out _v)) SendModifier = _v; } 
                else if (s[0] == "SendKey") { uint _v; if (uint.TryParse(s[1], out _v) && _v != 0) SendHotkey = _v; } 
                else if (s[0] == "DashModifier") { uint _v; if (uint.TryParse(s[1], out _v)) DashModifier = _v; }
                else if (s[0] == "DashKey") { uint _v; if (uint.TryParse(s[1], out _v)) { DashHotkey = _v; dashSaved = true; } }
                else if (s[0] == "Sound") { int snd; if (int.TryParse(s[1], out snd)) SoundEnabled = snd == 1; }
                else if (s[0] == "Notify") { int noti; if (int.TryParse(s[1], out noti)) NotificationsEnabled = noti == 1; }
                else if (s[0] == "HookMode") { int hk; if (int.TryParse(s[1], out hk)) HookModeRegister = hk == 1; }
                else if (s[0] == "AutoStart") AutoStartEnabled = s[1] != "0";
                else if (s[0] == "KakaoProcs") SetKakaoProcNames(s[1]);
                else if (s[0] == "ScreenshotDir") { ScreenshotDirOverride = l.Substring(l.IndexOf('=') + 1).Trim(); }   // 빈 값 = Windows 기본 스크린샷 폴더
                else if (s[0] == "DoubleSpace") { int ds; if (int.TryParse(s[1], out ds)) DoubleSpaceDashboardEnabled = ds == 1; }
                else if (s[0] == "Profile") { try { _profile = (PerfProfile)Enum.Parse(typeof(PerfProfile), s[1]); _profileExplicit = true; } catch { } }
                else if (s[0] == "TotalSuccess") int.TryParse(s[1], out TotalSuccess);
                else if (s[0] == "TotalFail") int.TryParse(s[1], out TotalFail);
                else if (s[0] == "TotalTimeMs") long.TryParse(s[1], out TotalTimeMs);
            }
            return dashSaved;
        }

        // 카카오톡의 프로세스 이름이 또 바뀌면 설정 파일의 이 줄만 고치면 된다(예: KakaoProcs=KakaoTalk,KakaoTalkUI,새이름)
        private static void SetKakaoProcNames(string value) {
            string[] parts = value.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            int n = 0;
            for (int pi = 0; pi < parts.Length; pi++) { parts[pi] = parts[pi].Trim(); if (parts[pi].Length > 0) n++; }
            if (n > 0) {   // 빈 값으로 카카오톡을 못 찾는 일이 없게 기본값을 둔다
                string[] names = new string[n];
                int k = 0;
                for (int pi = 0; pi < parts.Length; pi++) { if (parts[pi].Length > 0) names[k++] = parts[pi]; }
                KakaoProcNames = names;
            }
        }

        // 설정을 모두 파일에 쓴다. false = 쓰지 못했고 예전 설정이 남아 있다
        public static bool SaveSettings() {
            string tmpPath = _settingsPath + ".tmp";
            try {
                // 임시 파일에 다 쓴 뒤 바꾼다. 도중에 꺼져도 예전 설정이 남는다
                File.WriteAllLines(tmpPath, new string[] {
                    "ClipboardModifier=" + ClipboardModifier,
                    "ClipboardKey=" + ClipboardHotkey,
                    "Modifier=" + CurrentModifier,
                    "Key=" + CurrentHotkey,
                    "SendModifier=" + SendModifier,
                    "SendKey=" + SendHotkey,
                    "DashModifier=" + DashModifier,
                    "DashKey=" + DashHotkey,
                    "Sound=" + (SoundEnabled ? "1" : "0"),
                    "Notify=" + (NotificationsEnabled ? "1" : "0"),
                    "HookMode=" + (HookModeRegister ? "1" : "0"),
                    "AutoStart=" + (AutoStartEnabled ? "1" : "0"),
                    "KakaoProcs=" + string.Join(",", KakaoProcNames),
                    "ScreenshotDir=" + ScreenshotDirOverride,
                    "DoubleSpace=" + (DoubleSpaceDashboardEnabled ? "1" : "0"),
                    "Profile=" + _profile.ToString(),
                    "TotalSuccess=" + TotalSuccess,
                    "TotalFail=" + TotalFail,
                    "TotalTimeMs=" + TotalTimeMs
                });
                if (File.Exists(_settingsPath)) {
                    try { File.Replace(tmpPath, _settingsPath, null); }
                    catch {
                        File.Copy(tmpPath, _settingsPath, true); File.Delete(tmpPath);   // 먼저 지우지 않는다. 실패하면 예전 설정이 남는다
                    }
                } else {
                    File.Move(tmpPath, _settingsPath);
                }
                return true;
            } catch (Exception ex) {
                if (ex is AccessViolationException) { try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { } }
                Log("SaveSettings Error: " + ex.Message);
                return false;
            }
        }

        internal static bool DashKeyConflicts() {
            return DashHotkey != 0 && ((DashHotkey == ClipboardHotkey && DashModifier == ClipboardModifier) || (DashHotkey == CurrentHotkey && DashModifier == CurrentModifier) || (DashHotkey == SendHotkey && (DashModifier == SendModifier || DashModifier == (SendModifier | MOD_SHIFT))));
        }

        // 이 PC에 맞는 성능 등급을 정한다. 직접 고른 등급이 있으면 부르지 않는다
        private static void DetectEnvironment() {
            try {
                long[] times = new long[3];
                for (int r = 0; r < 3; r++) {
                    Stopwatch sw = Stopwatch.StartNew();
                    double d = 0; for (int i = 0; i < 1000000; i++) d += Math.Sqrt(i);
                    times[r] = sw.ElapsedMilliseconds;
                }
                Array.Sort(times);
                long ms = times[1];

                _profile = ms < 15 ? PerfProfile.Turbo
                         : ms < 40 ? PerfProfile.Standard
                         : PerfProfile.Conservative;

                Log(string.Format("Environment: CPU Bench={0}ms, Auto-Profile={1}", ms, _profile));
            } catch { }
        }

        private static string FormatHotkey(uint mod, uint key) {
            string res = "";
            if ((mod & MOD_CTRL) != 0) res += "Ctrl + ";
            if ((mod & MOD_SHIFT) != 0) res += "Shift + ";
            if ((mod & MOD_ALT) != 0) res += "Alt + ";
            res += ((Keys)key).ToString();
            return res;
        }

        private static uint ToModifiers(bool alt, bool ctrl, bool shift) { return (alt ? MOD_ALT : 0) | (ctrl ? MOD_CTRL : 0) | (shift ? MOD_SHIFT : 0); }
        private static bool IsFunctionKey(uint vk) { return vk >= (uint)Keys.F1 && vk <= (uint)Keys.F24; }

        // 화면과 알림에 쓰는 지금의 키 이름. 대시보드 키를 껐을 때(DashHotkey 0)의 문구는 부르는 쪽이 정한다
        internal static string ClipboardKeyName() { return FormatHotkey(ClipboardModifier, ClipboardHotkey); }
        internal static string CaptureKeyName() { return FormatHotkey(CurrentModifier, CurrentHotkey); }
        internal static string DashboardKeyName() { return FormatHotkey(DashModifier, DashHotkey); }
        internal static string SendKeyName() { return FormatHotkey(SendModifier, SendHotkey); }

        // 단축키 이름 뒤에 붙는 조사(F3을/F4를, F3으로/F4로)
        internal static string KeyObj(string key) { return key + ("01367LMNR".IndexOf(key[key.Length - 1]) >= 0 || key.EndsWith("8") ? "을" : "를"); }
        internal static string KeyBy(string key) { return key + ("036MN".IndexOf(key[key.Length - 1]) >= 0 ? "으로" : "로"); }

        internal sealed class SettingsForm : PlainForm {
            private static readonly string[] Names = { "복사한 사진 모으기", "화면 캡처", "모두 보내기", "대시보드 열기" };
            private static readonly string[] Notes = { "브라우저에서만 동작합니다", "캡처한 사진을 대기열에 모읍니다", "카카오톡과 휴대폰 연결에서만 동작합니다", "크롬·엣지·웨일, 카카오톡, 휴대폰 연결, 바탕화면" };
            private readonly uint[] _mod = SavedModifiers(), _key = SavedKeys();   // 저장을 눌러야 적용된다
            private readonly DashButton[] _btn = new DashButton[Names.Length]; private readonly DashButton _off;
            private int _waiting = -1; private string _msg = "";
            private int _wait { get { return _waiting; } set { _waiting = value; if (HotKeyForm.Instance != null) HotKeyForm.Instance.SetListening(value >= 0); } }
            private int Row { get { return Math.Min(Ui.S(60), (ClientSize.Height - Ui.S(160)) / Names.Length); } }   // 낮은 화면에서는 줄 간격을 줄인다


            public SettingsForm() : base("PASTES+ 단축키 설정", 480, 400) {
                for (int i = 0; i < Names.Length; i++) { int n = i; _btn[i] = Btn("", 316, Ui.S(62) + Row * i, 144, () => { _wait = _wait == n ? -1 : n; _msg = ""; RefreshKeys(); }); }
                _off = Btn("끄기", 248, Ui.S(62) + Row * 3, 60, () => { _key[3] = _mod[3] = 0; _wait = -1; _msg = ""; RefreshKeys(); });
                _off.AccessibleName = "대시보드 단축키 끄기";
                int by = ClientSize.Height - Ui.S(52); Btn("취소", 284, by, 84, Close); Btn("저장", 376, by, 84, Save);
                RefreshKeys();
            }
            private void RefreshKeys() {
                for (int i = 0; i < Names.Length; i++) { _btn[i].Text = _wait == i ? "새 키를 누르세요" : _key[i] == 0 ? "꺼짐" : FormatHotkey(_mod[i], _key[i]); _btn[i].AccessibleName = Names[i] + ", " + _btn[i].Text; _btn[i].Invalidate(); }
                _off.Dim = _key[3] == 0; _off.Invalidate(); Invalidate();
            }
            protected override void OnFormClosed(FormClosedEventArgs e) { _wait = -1; base.OnFormClosed(e); }
            protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (_wait >= 0) { _wait = -1; RefreshKeys(); } }
            protected override bool ProcessCmdKey(ref Message m, Keys k) {
                if (_wait < 0) return base.ProcessCmdKey(ref m, k);
                Keys code = k & Keys.KeyCode;
                if (code == Keys.ShiftKey || code == Keys.ControlKey || code == Keys.Menu || code == Keys.LWin || code == Keys.RWin) return true;
                if (k == Keys.Escape) { _wait = -1; RefreshKeys(); return true; }
                uint mod = ToModifiers((k & Keys.Alt) != 0, (k & Keys.Control) != 0, (k & Keys.Shift) != 0);
                // 일반 키 하나만 정하면 그 글자를 칠 수 없게 된다
                if (mod == 0 && !IsFunctionKey((uint)code)) _msg = "F1~F24이거나 Ctrl·Alt·Shift와 함께 누르는 키만 쓸 수 있습니다";
                else { _mod[_wait] = mod; _key[_wait] = (uint)code; if (HotKeyForm.Instance != null) HotKeyForm.Instance.Hold((uint)code); _wait = -1; _msg = ""; }
                RefreshKeys(); return true;
            }
            // 순서는 Names와 같다
            private static uint[] SavedModifiers() { return new uint[] { ClipboardModifier, CurrentModifier, SendModifier, DashModifier }; }
            private static uint[] SavedKeys() { return new uint[] { ClipboardHotkey, CurrentHotkey, SendHotkey, DashHotkey }; }
            private static void Put(uint[] m, uint[] k) { ClipboardModifier = m[0]; ClipboardHotkey = k[0]; CurrentModifier = m[1]; CurrentHotkey = k[1]; SendModifier = m[2]; SendHotkey = k[2]; DashModifier = m[3]; DashHotkey = k[3]; }
            private string Problem(uint[] oldMod, uint[] oldKey) {
                if ((_mod[2] & MOD_SHIFT) != 0) return "모두 보내기에는 Shift를 쓸 수 없습니다. Shift와 함께 누르면 모두 비우기입니다";   // 훅에서 Shift+전송키가 먼저 비우기로 처리된다
                for (int i = 0; i < 3; i++) for (int j = i + 1; j < 3; j++) if (_mod[i] == _mod[j] && _key[i] == _key[j]) return Names[i] + ", " + Names[j] + "의 키가 같습니다";
                for (int i = 0; i < 2; i++) if (_key[i] == _key[2] && _mod[i] == (_mod[2] | MOD_SHIFT)) return Names[i] + "의 키가 모두 비우기 키와 같습니다";
                if (DashKeyConflicts()) return "대시보드 열기 키가 다른 기능의 키와 같습니다";
                for (int i = 0; i < Names.Length; i++) {
                    if (_key[i] == 0 || (_mod[i] == oldMod[i] && _key[i] == oldKey[i])) continue;   // 그대로 둔 키는 비상 모드에서 이 프로그램이 이미 차지하고 있다
                    if (!RegisterHotKey(Handle, 9000 + i, _mod[i], _key[i])) return KeyObj(FormatHotkey(_mod[i], _key[i])) + " 다른 프로그램이 쓰고 있습니다";
                    UnregisterHotKey(Handle, 9000 + i);
                }
                return null;
            }
            private void Save() {
                uint[] om = SavedModifiers(), ok = SavedKeys();
                Put(_mod, _key);
                string bad = Problem(om, ok);
                if (bad == null && !SaveSettings()) bad = "설정을 저장하지 못했습니다. 잠시 뒤 다시 저장하세요";
                if (bad != null) { Put(om, ok); _wait = -1; _msg = bad; RefreshKeys(); return; }
                if (HotKeyForm.Instance != null) HotKeyForm.Instance.UpdateRegistration();
                Close();
            }
            protected override void OnPaint(PaintEventArgs e) {
                base.OnPaint(e); Graphics g = e.Graphics;
                TextRenderer.DrawText(g, "바꿀 키를 누른 뒤 새 단축키를 누르세요", Ui.F(13), new Point(Ui.S(20), Ui.S(20)), Ui.Second);
                for (int i = 0; i < Names.Length; i++) {
                    int y = Ui.S(60) + Row * i;
                    TextRenderer.DrawText(g, Names[i], Ui.F(14, true), new Point(Ui.S(20), y), Ui.Text);
                    TextRenderer.DrawText(g, Notes[i], Ui.F(12), new Rectangle(Ui.S(20), y + Ui.S(21), Ui.S(i == 3 ? 224 : 290), Ui.S(34)), Ui.Second, WRAP);
                }
                TextRenderer.DrawText(g, _msg, Ui.F(13), new Rectangle(Ui.S(20), ClientSize.Height - Ui.S(96), Ui.S(440), Ui.S(40)), Ui.Red, WRAP);
            }
        }

        #endregion

        #region 04 단축키
        // 역할: 키 입력을 판정해 작업을 시작한다.
        // 시작점: HotKeyForm.HookCallback(평소), HotKeyForm.WndProc(비상 모드: 트레이 메뉴에서 켜면 훅 대신 RegisterHotKey)
        // 주의: 훅 안에서 창을 만들거나 파일을 쓰지 않는다. Dash.Post, 새 스레드, LogSoon으로 넘긴다.
        // 단축키를 추가할 때: 02 기본값, 03 읽기·쓰기·설정 창(Names, SavedModifiers, SavedKeys, Put), HandleKeyDown과 WndProc, 비상 모드의 등록과 해제, 22 설명서, 23 연습 모드

        class HotKeyForm : Form {
            public static HotKeyForm Instance;
            public static readonly FontFamily KoreanFamily;
            static HotKeyForm() {
                string[] candidates = { "맑은 고딕", "Malgun Gothic", "Segoe UI", "Tahoma" };
                foreach (string name in candidates) {
                    try {
                        using (var ff = new FontFamily(name)) {
                            KoreanFamily = new FontFamily(name);
                            break;
                        }
                    } catch { }
                }
                if (KoreanFamily == null) {
                    KoreanFamily = FontFamily.GenericSansSerif;
                }
            }
            private IntPtr _hookID = IntPtr.Zero;
            public IntPtr HookHandle { get { return _hookID; } }
            private static LowLevelKeyboardProc _staticProc;
            private bool _isHookContext;
            
            
            private const int HOTKEY_CLIP_ID  = 0x2000;
            private const int HOTKEY_ACCUM_ID = 0x2001;
            private const int HOTKEY_SEND_ID  = 0x2002;
            public bool _useRegisterHotKey = false;
            
            // 기능을 실행한 키를 누르고 있는 동안의 반복 입력을 막는다. 뗀 신호를 놓쳐도 1.5초 뒤에는 풀린다
            private uint _heldKey; private int _heldAt;
            public void Hold(uint vk) { _heldKey = vk; _heldAt = Environment.TickCount; }
            private bool SwallowDash(uint vk, Action a) { Hold(vk); Dash.Post(a); return true; }
            public void ReleaseHeldKey() { _heldKey = 0; }
            private bool IsHeld(uint vk) {
                if (_heldKey == 0 || vk != _heldKey) return false;
                if (unchecked(Environment.TickCount - _heldAt) >= 1500) { _heldKey = 0; return false; }
                _heldAt = Environment.TickCount; return true;
            }
            // 설정 창이 새 키를 받는 동안에는 단축키를 실행하지 않는다
            private bool _listening;
            public void SetListening(bool on) {
                if (on == _listening) return;
                _listening = on;
                if (_useRegisterHotKey) { if (on) UnregisterAll(); else if (!Program.IsPaused) SwitchToRegisterHotKey(); }
            }
            public void PauseChanged() { ReleaseHeldKey(); if (_useRegisterHotKey) { if (Program.IsPaused) UnregisterAll(); else SwitchToRegisterHotKey(); } }
            // F2, F4, 비우기를 새 스레드에서 시작한다. 클립보드를 쓰려면 STA여야 한다
            private static void StartSta(ThreadStart work) { Thread t = new Thread(work); t.SetApartmentState(ApartmentState.STA); t.Start(); }
            private static void LogSoon(string m) { ThreadPool.QueueUserWorkItem(o => Log(m)); }   // 훅 안에서는 파일 쓰기를 기다리지 않는다
            private static bool SendKeyIsFunctionKey { get { return IsFunctionKey(SendHotkey); } }   // F키가 아니면 정한 조합만 가로챈다(글자 입력 보호)
            // 대시보드 열기·닫기 키인가. true면 삼킨다
            private bool HandleDashKey(uint vk, uint mod) {
                bool dashKey = DashHotkey != 0 && vk == DashHotkey && mod == DashModifier && ((GetAsyncKeyState(0x5B) | GetAsyncKeyState(0x5C)) & 0x8000) == 0;
                bool esc = vk == 0x1B, send = vk == SendHotkey && (SendKeyIsFunctionKey ? (mod & MOD_SHIFT) == 0 : mod == SendModifier);   // Shift+F4는 비우기
                if (!dashKey && !esc && !send) return false;
                IntPtr fg = GetForegroundWindow();
                if (Dash.Visible) {
                    if (Dash.IsOwn(fg) && (esc || (fg != Dash.Window.Handle && !(Form.ActiveForm is LightboxForm)))) return false;   // 이 프로그램 창이 앞이면 Esc는 그 창이, 설정 창에서는 모든 키를 직접 받는다
                    return SwallowDash(vk, () => Dash.Close(true));
                }
                if (!dashKey || Dash.IsOwn(fg) || !Dash.KeyWorksOn(fg)) return false;
                return SwallowDash(vk, Dash.Open);
            }

            public bool ReinstallHook() {   // 누르고 있는 키의 기록은 그대로 둔다(1분마다 다시 걸 때 반복 입력이 새 입력으로 바뀌지 않게)
                if (_hookID != IntPtr.Zero) UnhookWindowsHookEx(_hookID);
                _hookID = SetWindowsHookEx(13, _staticProc, GetModuleHandle(Process.GetCurrentProcess().MainModule.ModuleName), 0);
                return _hookID != IntPtr.Zero;
            }

            public void SwitchToRegisterHotKey() {
                if (_hookID != IntPtr.Zero) { UnhookWindowsHookEx(_hookID); _hookID = IntPtr.Zero; }
                UnregisterAll();
                
                bool ok0 = RegisterHotKey(this.Handle, HOTKEY_CLIP_ID, ClipboardModifier | MOD_NOREPEAT, ClipboardHotkey);
                bool ok1 = RegisterHotKey(this.Handle, HOTKEY_ACCUM_ID, CurrentModifier | MOD_NOREPEAT, CurrentHotkey);
                bool ok2 = RegisterHotKey(this.Handle, HOTKEY_SEND_ID, SendModifier | MOD_NOREPEAT, SendHotkey);   // 대시보드를 닫은 F4를 길게 눌러도 전송으로 이어지지 않게
                
                if (ok0 && ok1 && ok2) {
                    _useRegisterHotKey = true;
                    if (Program.IsPaused) UnregisterAll();   // 일시정지를 풀 때 다시 잡는다
                    Log("Switched to RegisterHotKey mode (Clip/Accum/Send glob occupied).");
                } else {
                    Log("RegisterHotKey failed. Reinstalling LL hook.");
                    UnregisterAll();   // 일부만 등록된 키가 남지 않게
                    _useRegisterHotKey = false;
                    ReinstallHook();
                    ShowBalloon("비상 모드로 바꾸지 못했습니다", "다른 프로그램이 같은 단축키를 쓰고 있어 표준 모드로 계속합니다", ToolTipIcon.Warning, 2000);
                }
                HookModeRegister = _useRegisterHotKey;   // 메뉴와 설정은 실제 상태를 따른다
            }

            private void UnregisterAll() { foreach (int id in new int[] { HOTKEY_CLIP_ID, HOTKEY_ACCUM_ID, HOTKEY_SEND_ID }) UnregisterHotKey(this.Handle, id); }

            public void SwitchToLLHook() {
                if (_useRegisterHotKey) {
                    UnregisterAll();
                    _useRegisterHotKey = false;
                }
                HookModeRegister = false;
                ReinstallHook();
                Log("Switched back to LL Hook mode.");
            }

            // 비상 모드의 단축키 처리. 평소에는 HookCallback이 받는다
            protected override void WndProc(ref Message m) {
                if (m.Msg == WM_HOTKEY && !Program.IsPaused && !_listening) {
                    int hotkeyId = m.WParam.ToInt32();
                    
                    // 연습 모드에서는 실제로 캡처하거나 보내지 않고 연습 창에 알린다
                    SandboxForm sb = Program._activeSandbox;
                    if (Program._sandboxMode && sb != null && !sb.IsDisposed) {
                        try { sb.BeginInvoke(hotkeyId == HOTKEY_SEND_ID ? (Action)sb.PerformMockSend : sb.PerformMockCapture); } catch { }
                        base.WndProc(ref m);
                        return;
                    }
                    
                    if (hotkeyId == HOTKEY_CLIP_ID) {
                        StartSta(DirectClipboardAccumWorkflow);
                    }
                    else if (hotkeyId == HOTKEY_ACCUM_ID) {
                        StartSnipWorkflow();
                    }
                    else if (hotkeyId == HOTKEY_SEND_ID && Dash.Visible) Dash.Close(true);
                    else if (hotkeyId == HOTKEY_SEND_ID) {
                        IntPtr target = GetForegroundWindow();
                        StartSta(() => SendBatchWorkflow(target));
                    }
                }
                base.WndProc(ref m);
            }

            protected override void OnShown(EventArgs e) {
                base.OnShown(e);
                if (!_isHookContext) {
                    this.Activate();
                    this.Focus();
                }
            }

            public HotKeyForm(bool isHookContext) {
                _isHookContext = isHookContext;
                Instance = this;
                this.FormBorderStyle = FormBorderStyle.None;
                this.ShowInTaskbar = false;
                this.Size = new Size(1, 1);
                this.StartPosition = FormStartPosition.Manual;
                this.Location = new Point(-32000, -32000);
                this.Show();
                this.Visible = false;

                _staticProc = HookCallback;
                if (HookModeRegister) {
                    SwitchToRegisterHotKey();
                } else {
                    if (ReinstallHook()) Log("Hotkey Hook Registration: SUCCESS");
                }
            }

            public void UpdateRegistration() {
                if (_useRegisterHotKey && !Program.IsPaused && !_listening) {
                    SwitchToRegisterHotKey();
                }
                Log(string.Format("Hotkeys updated: Clip={0}({1}) | Accum={2}({3}) | Send={4}({5})", ClipboardHotkey, ClipboardModifier, CurrentHotkey, CurrentModifier, SendHotkey, SendModifier));
            }
            
            // 키보드 훅. 제한 시간을 넘기면 Windows가 훅을 없애므로 판정과 키 삼키기만 하고, 일은 Dash.Post나 새 스레드로 넘긴다
            private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam) {
                try {
                    if (Program.IsPaused) return CallNextHookEx(_hookID, nCode, wParam, lParam);

                    // 키를 뗀 신호는 막지 않는다
                    if (nCode >= 0 && (wParam == (IntPtr)WM_KEYUP || wParam == (IntPtr)WM_SYSKEYUP)) {
                        HandleKeyUp(((KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT))).vkCode);
                        return CallNextHookEx(_hookID, nCode, wParam, lParam);
                    }
                    if (_listening) return CallNextHookEx(_hookID, nCode, wParam, lParam);

                    if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN)) {
                        KBDLLHOOKSTRUCT ks = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                        bool injected = (ks.flags & 0x10) != 0;   // 프로그램이 보낸 입력은 보지 않는다
                        if (!injected && HandleKeyDown(ks.vkCode)) return (IntPtr)1;
                    }
                } catch (Exception ex) {
                    LogSoon("HookCallback Critical Exception: " + ex.ToString());
                }
                return CallNextHookEx(_hookID, nCode, wParam, lParam);
            }

            private void HandleKeyUp(uint vk) {
                if (vk == VK_SPACE) _spaceReleased = true;
                if (vk == _heldKey) _heldKey = 0;
            }

            // 누른 키를 위에서부터 차례로 판정한다. true면 앞 창에 전달하지 않는다
            private bool HandleKeyDown(uint vk) {
                if (IsHeld(vk)) return true;
                if (IsTypingKey(vk)) _lastInputKeyTick = Environment.TickCount;
                if (TryHandleSandboxKey(vk)) return true;

                // 작업 중(F2, F3, F4)의 Esc는 취소로 적기만 하고 앞 창에도 그대로 전달한다
                if (vk == 0x1B /* VK_ESCAPE */ && IsWorkflowRunning) {
                    _escCancelRequested = true;
                    LogSoon("M1: ESC cancel requested during send workflow.");
                }
                uint mod = ReadModifiers();

                if (!_sandboxMode && HandleDashKey(vk, mod)) return true;
                if (vk == VK_SPACE && mod == 0 && !_sandboxMode && TryHandleDoubleSpace()) return true;
                if (vk == ClipboardHotkey && mod == ClipboardModifier && TryHandleClipboardKey(vk)) return true;   // 0 = 보조키 없이 눌렀을 때만

                // F3는 어느 창에서나 가로챈다
                if (vk == CurrentHotkey && mod == CurrentModifier) {
                    Dash.Post(StartSnipWorkflow);   // 연달아 누른 것은 StartSnipWorkflow가 거른다. 창 숨기기는 훅이 끝난 바로 뒤에
                    return true;
                }

                // Shift+전송 키는 비우기
                if (vk == SendHotkey && mod == (SendModifier | MOD_SHIFT)) {
                    Hold(vk);
                    StartSta(ClearAccumulatedQueueWorkflow);
                    return true;
                }
                return vk == SendHotkey && (SendKeyIsFunctionKey || mod == SendModifier) && TryHandleSendKey(vk, mod);
            }

            // 글자를 치는 중인지 알기 위해 마지막 입력 시각을 적을 키
            private static bool IsTypingKey(uint vk) {
                return (vk >= 0x41 && vk <= 0x5A) ||
                    (vk >= 0x30 && vk <= 0x39) ||
                    (vk >= 0x60 && vk <= 0x69) ||
                    vk == 0x08 || vk == 0x15 ||
                    (vk >= 0xBA && vk <= 0xC0) ||
                    (vk >= 0xDB && vk <= 0xDE) ||
                    vk == 0x0D || vk == 0x09 || vk == 0x2E ||   // Enter, Tab, Delete
                    vk == 0xE5 ||   // 한글을 조합하는 중의 키
                    (vk >= 0x6A && vk <= 0x6F);   // 숫자판의 연산 키
            }

            private static uint ReadModifiers() {
                bool alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
                bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
                bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
                return ToModifiers(alt, ctrl, shift);
            }

            // 연습 중에는 F2, F3, F4가 연습 창에서만 동작한다
            private bool TryHandleSandboxKey(uint vk) {
                SandboxForm sb = _activeSandbox;
                if (!_sandboxMode || sb == null || sb.IsDisposed || (vk != ClipboardHotkey && vk != CurrentHotkey && vk != SendHotkey)) return false;
                Hold(vk);
                sb.BeginInvoke(vk == SendHotkey ? (Action)sb.PerformMockSend : sb.PerformMockCapture);
                return true;
            }

            // 스페이스 두 번으로 대시보드. 두 번째 스페이스만 삼킨다
            private static bool TryHandleDoubleSpace() {
                bool dashFg = Dash.IsOwn(GetForegroundWindow());   // 이 프로그램 창에서는 스페이스가 다른 일을 한다
                if (dashFg || !DoubleSpaceDashboardEnabled || IsTextInputFocused()) return false;
                DateTime now = DateTime.UtcNow;
                if (_spaceReleased && (now - _lastSpaceTime).TotalMilliseconds <= 300 && !string.Equals(GetWindowProcessName(GetForegroundWindow()), "EXCEL", StringComparison.OrdinalIgnoreCase)) {
                    _lastSpaceTime = DateTime.MinValue;
                    _spaceReleased = false;
                    Dash.Post(Dash.Toggle);   // 훅 안에서 창을 만들면 제한 시간을 넘겨 Windows가 훅을 없앨 수 있다
                    return true;
                }
                if (_spaceReleased) {
                    _lastSpaceTime = now;
                    _spaceReleased = false;
                }
                return false;
            }

            // F2는 브라우저가 앞일 때만 가로챈다
            private bool TryHandleClipboardKey(uint vk) {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                string cls = WindowClass(fg);
                if (cls != "Chrome_WidgetWin_1" && cls != "MozillaWindowClass") return false;
                Hold(vk);
                StartSta(DirectClipboardAccumWorkflow);
                return true;
            }

            // 카카오톡과 휴대폰 연결에서 전송 키를 가로챈다. F키이면 보조키가 붙어도 삼킨다(Alt+F4가 전달되면 대화방이 닫힌다). 전송은 정한 조합일 때만 한다
            private bool TryHandleSendKey(uint vk, uint mod) {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                string cls = WindowClass(fg), title = WindowTitle(fg);
                string procName = GetWindowProcessName(fg);
                bool isKakao = IsKakaoWindow(procName, cls);
                bool isPhoneLink = IsPhoneLinkWindow(cls, title);
                if (!isKakao && !isPhoneLink) {
                    // 보내지 못한 이유를 남긴다. 예전에 이 기록이 없어 카카오톡이 바뀐 것을 늦게 알았다
                    LogSoon(string.Format("HookCallback: F4 ignored — unrecognized window Cls='{0}', Proc='{1}', Title='{2}'",
                                      cls, procName, title));
                    return false;
                }
                if (mod == SendModifier) {
                    Hold(vk);   // 길게 눌러도 한 번만(10장 재확인을 저절로 통과하거나 다시 보내지 않게)
                    StartSta(() => SendBatchWorkflow(fg));
                } else {
                    // 정한 조합이 아니면 보내지도 전달하지도 않는다
                    LogSoon("HookCallback: F4 with stray modifier on Kakao/PhoneLink swallowed (no-op).");
                    ShowBalloon("보내지 않았습니다", "다른 키를 떼고 " + KeyObj(SendKeyName()) + " 누르세요", ToolTipIcon.Warning, 1200);
                }
                return true;
            }

            protected override void Dispose(bool disposing) {
                if (disposing) {
                    if (this.Region != null) {
                        try { this.Region.Dispose(); } catch { }
                        this.Region = null;
                    }
                }
                if (_isHookContext && _hookID != IntPtr.Zero) UnhookWindowsHookEx(_hookID);
                base.Dispose(disposing);
            }
        }

        // 글을 쓰는 중인가. 스페이스 두 번으로 대시보드를 열지 정할 때만 쓴다. 알 수 없으면 false
        public static bool IsTextInputFocused() {
            try {
                IntPtr fgWnd = GetForegroundWindow();
                if (fgWnd == IntPtr.Zero) return false;

                // 글자를 친 지 3초가 안 됐으면 입력 중으로 본다
                if (unchecked(Environment.TickCount - _lastInputKeyTick) < TYPING_GUARD_MS) {
                    return true;
                }

                uint pid;
                uint threadId = GetWindowThreadProcessId(fgWnd, out pid);
                GUITHREADINFO gui = new GUITHREADINFO();
                gui.cbSize = Marshal.SizeOf(gui);
                
                bool guiOk = GetGUIThreadInfo(0, ref gui);
                if (!guiOk) {
                    guiOk = GetGUIThreadInfo(threadId, ref gui);
                }
                
                if (!guiOk) return false;   // 알 수 없으면 두 번 스페이스를 받는다
                if (gui.hwndCaret != IntPtr.Zero) return true;
                
                IntPtr focusHwnd = (gui.hwndFocus != IntPtr.Zero) ? gui.hwndFocus : fgWnd;
                string cn = WindowClass(focusHwnd).ToLowerInvariant();
                
                // 입력 커서가 확인되는 창
                if (cn.Contains("edit") || cn.Contains("text") || cn.Contains("input") ||
                    cn.Contains("rich") || cn.Contains("document") || cn.Contains("scintilla") ||
                    cn.Contains("corewindow")) {
                    return true;
                }

                // 브라우저처럼 커서를 알려 주지 않는 창은 위의 3초 규칙으로만 막는다
                return false;
            } catch {
                return false;
            }
        }

        #endregion

        #region 05 F2 복사한 사진 모으기
        // 역할: 브라우저에서 복사한 사진 한 장을 대기열에 넣는다.
        // 시작점: DirectClipboardAccumWorkflow

        // F2. 클립보드의 사진 한 장을 대기열에 넣는다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static void DirectClipboardAccumWorkflow() {
            if (Interlocked.CompareExchange(ref _isProcessing, GATE_WORK, GATE_FREE) != GATE_FREE) {
                Log("DirectClipboardAccumWorkflow [Abort]: Another workflow is already running.");
                return;
            }
            _escCancelRequested = false;   // 작업 자리를 얻은 뒤에 지난 취소를 지운다
            IsWorkflowRunning = true;
            RefreshTray();

            try {
                Log("DirectClipboardAccumWorkflow: --- Direct Clipboard Accumulate Start ---");
                string basePathNoExt = NewQueuePath();
                
                bool hasDib = false;
                try { hasDib = IsClipboardFormatAvailable(CF_DIB); } catch {}
                
                if (hasDib) {
                    byte[] rawDib = ExtractClipboardDIBToMemory();
                    if (rawDib != null) {
                        if (!QueueAsyncSave(rawDib, basePathNoExt, null, () => _escCancelRequested) && _escCancelRequested) {
                            ShowClipReadFailure(ClipReadResult.Cancelled, "수집", "", "");
                            PlaySound(false);
                        }
                        return;
                    }
                }

                // DIB를 얻지 못했을 때의 느린 길
                ClipReadResult readResult;
                string realPath = ReadClipboardImageToPath(basePathNoExt, ShowClipWaitNotice, () => _escCancelRequested, out readResult);
                DropIfCancelled(ref realPath, ref readResult);
                if (realPath != null) {
                    AcceptCopiedFile(realPath);
                } else {
                    Log("DirectClipboardAccumWorkflow: SaveClipboardImageToPath returned null (" + readResult + ").");
                    ShowClipReadFailure(readResult, "수집", "복사한 사진이 없습니다", "사진을 복사한 뒤 다시 누르세요.");
                    PlaySound(false);
                }
            }
            catch (Exception ex) {
                Log("DirectClipboardAccumWorkflow Error: " + ex.ToString());
                PlaySound(false);
            }
            finally {
                Log("DirectClipboardAccumWorkflow [Finally]: Cleaning up state...");
                IsWorkflowRunning = false;
                RefreshTray();
                Interlocked.Exchange(ref _isProcessing, GATE_FREE);
                Log("DirectClipboardAccumWorkflow [Finally]: Done.");
            }
        }

        // 느린 길로 읽은 파일을 대기열에 넣는다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static void AcceptCopiedFile(string realPath) {
            try { Thread.Sleep(FILE_SETTLE_MS); } catch { }
            int got = 0;
            lock (_accumLock) {
                if (_escCancelRequested) {   // 잠금을 기다리는 동안의 취소. 가득 찬 것과 겹치면 취소로 알린다
                    DeleteTempFile(realPath);
                    ShowClipReadFailure(ClipReadResult.Cancelled, "수집", "", "");
                } else if (_accumulatedImagePaths.Count >= MAX_QUEUE) {
                    Log("DirectClipboardAccum: Queue cap (" + MAX_QUEUE + ") reached — image discarded.");
                    ShowQueueFullNotice();
                    DeleteTempFile(realPath);
                } else {
                    _accumulatedImagePaths.Add(realPath);
                    Log("Accumulated image from F2 Direct Clipboard: " + realPath);
                    got = _accumulatedImagePaths.Count;
                }
            }
            FinishFileAccumulation(got, realPath);
        }

        // 파일로 받은 사진(F2의 느린 길, F3)을 넣은 뒤의 안내, 저장, 소리, 화면. got = 넣은 뒤의 장수, 0이면 넣지 못했다
        private static void FinishFileAccumulation(int got, string realPath) {
            if (got > 0) NoticeGotFile(got, realPath);   // 앞 창 이름을 읽으므로 잠금 밖에서
            PersistEmergencyQueue();
            PlaySound(got > 0);
            if (got > 0) RefreshDashboard();
        }

        #endregion

        #region 06 F3 화면 캡처와 요청 넘기기
        // 역할: 캡처 창을 띄우고 폴더와 클립보드에서 결과를 최대 10초 찾는다.
        // 시작점: StartSnipWorkflow → ClipboardSnipMonitorWorkflow
        // 주의: 연달아 누르면 앞 감시가 마지막 확인을 한 뒤 기준값을 다음 요청에 넘긴다(LeaveSnipCarry, TakeSnipCarry). 이 순서를 바꾸면 캡처를 잃는다.

        internal static void StartSnipWorkflow() {
            int now = Environment.TickCount;
            int last = Interlocked.Exchange(ref _lastF3Tick, now);   // 무시한 입력도 적어 길게 누른 키를 한 번으로 센다
            if (last != 0 && unchecked(now - last) < F3_DEBOUNCE_MS) { Interlocked.Increment(ref _f3Debounced); return; }
            int gen = Interlocked.Increment(ref _snipGen);   // 진행 중인 감시가 이 번호를 보고 자리를 넘긴다
            try {
                Notices.BeginCapture(gen); Dash.Close(true);   // 캡처 화면에 찍히지 않게
                Thread t = new Thread(() => { try { ClipboardSnipMonitorWorkflow(gen); } finally { Notices.EndCapture(gen); } });   // 어떻게 끝나도 알림을 다시 허용
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
            } catch (Exception ex) { Log("StartSnipWorkflow Error: " + ex.Message); Notices.EndCapture(gen); }
        }

        // F3 감시 한 번. 사진 한 장을 받거나, 새 F3에 자리와 기준값을 넘기거나, 10초 뒤 끝난다. 0.2초마다 폴더를 먼저 보고 클립보드를 본다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static void ClipboardSnipMonitorWorkflow(int myGen) {
            if (!TryAcquireSnipGate(myGen)) return;
            int deb = Interlocked.Exchange(ref _f3Debounced, 0);
            if (deb > 0) Log("F3 debounce: ignored " + deb + " repeated press(es) since last snip.");
            try { Task.Run(() => PurgeSnipOriginals()); } catch { }   // 오래 켜 둔 PC에서도 12시간 지난 원본을 정리한다
            IsWorkflowRunning = true;
            _escCancelRequested = false;
            RefreshTray();

            try {
                Log("ClipboardSnipMonitorWorkflow: --- Snip & Accumulate Start (gen=" + myGen + ") ---");

                // 캡처 없이 넘어온 앞 감시가 있으면 그 캡처 창이 아직 열려 있을 수 있다. 방금 들어온 캡처를 지우지 않도록 클립보드를 비우지 않고 기준값을 이어받는다
                DateTime carrySinceUtc; uint carrySeq;
                bool carry = TakeSnipCarry(myGen, out carrySinceUtc, out carrySeq);

                // 클립보드의 앞 사진을 지운다. 캡처 도구가 8~12초 붙잡는 경우에는 재시도가 소용없어 2번만 한다(8번 하면 캡처 창이 0.54초 늦게 떴다).
                // 지우지 못해도 아래의 순번, 0.4초, 중복 확인이 앞 사진을 거른다.
                if (carry) Log("ClipboardSnipMonitorWorkflow: Carry-over from superseded F3 — clipboard kept, baseline inherited.");
                else Log("ClipboardSnipMonitorWorkflow: Clearing clipboard (verified-empty loop)...");
                if (!carry) ClearSnipClipboard();

                uint seqBefore = carry ? carrySeq : GetClipboardSequenceNumber();

                // 0.4초 안에 생긴 파일은 앞 캡처의 것으로 본다. 파일은 클립보드보다 최대 0.17초쯤 늦게 생긴다
                string shotDir = GetScreenshotDir();
                DateTime shotSinceUtc = DateTime.UtcNow.AddMilliseconds(SNIP_MIN_AGE_MS);
                // 이어받은 경우에는 앞 감시의 기준 시각을 쓴다. 앞 캡처 창에서 찍은 파일이 새 기준보다 먼저 생겨 누락된 일이 있었다(2026-11-19, 3건)
                if (carry && carrySinceUtc < shotSinceUtc) shotSinceUtc = carrySinceUtc;
                DateTime shotDirStamp = DateTime.MinValue;
                System.Collections.Generic.HashSet<string> shotSkip = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Log("ClipboardSnipMonitorWorkflow: Screenshot folder watch = " + (shotDir ?? "(none — clipboard only)"));

                // 기다리는 사이 새 F3가 왔거나, 이어받은 캡처 창이 열려 있을 만하면(2.5초 이내) Win+Shift+S를 보내지 않는다
                bool overlayLikelyOpen = carry && unchecked(Environment.TickCount - _lastSnipInjectTick) < SNIP_OVERLAY_MS;
                if (_snipGen != myGen) Log("ClipboardSnipMonitorWorkflow: Superseded before trigger — Win+Shift+S skipped.");
                else if (overlayLikelyOpen) Log("ClipboardSnipMonitorWorkflow: Previous snip overlay likely still open — Win+Shift+S not re-sent.");
                else TriggerWindowsSnip();   // 입력이 하나라도 들어갔을 때만 보낸 때를 적는다

                Log("ClipboardSnipMonitorWorkflow: Starting clipboard polling loop (10s max)...");
                Stopwatch sw = Stopwatch.StartNew();
                bool snipCaptured = false;

                while (sw.ElapsedMilliseconds < SNIP_POLL_MS) {
                    if (IsShuttingDown) break;
                    if (_escCancelRequested) { Log("ClipboardSnipMonitorWorkflow: ESC cancel — aborting snip wait."); break; }
                    // 새 F3가 와도 바로 끝내지 않고 이번 한 번은 끝까지 확인한다. 바로 끝내면 방금 끝난 캡처를 잃는다
                    bool superseded = _snipGen != myGen;

                    // 먼저 스크린샷 폴더를 본다. 클립보드에 남은 앞 사진과 헷갈리지 않는다. 끝나기 직전에는 폴더의 수정 시각이 그대로여도 다시 훑는다
                    if (shotDir != null && TryTakeScreenshot(shotDir, shotSinceUtc, ref shotDirStamp, superseded || sw.ElapsedMilliseconds >= SNIP_LAST_SCAN_MS, shotSkip)) { snipCaptured = true; break; }

                    bool hasImage = false;
                    try {
                        hasImage = IsClipboardFormatAvailable(CF_BITMAP) || IsClipboardFormatAvailable(CF_DIB);
                    } catch { }

                    uint seqNow = GetClipboardSequenceNumber();
                    // 시작하고 0.4초 안에 보이는 사진은 사람이 찍을 수 없는 것이라 앞 사진으로 본다. 순번이 0이면 순번 비교는 하지 않는다
                    if (hasImage && sw.ElapsedMilliseconds >= SNIP_MIN_AGE_MS && (seqNow == 0 || seqNow != seqBefore)) {
                        Log("ClipboardSnipMonitorWorkflow: Detected NEW image (seq+latency)! Grabbing...");
                        string basePathNoExt = NewQueuePath();

                        bool hasDib = false;
                        try { hasDib = IsClipboardFormatAvailable(CF_DIB); } catch {}

                        if (hasDib) {
                            byte[] rawDib = ExtractClipboardDIBToMemory();
                            if (rawDib != null) {
                                // 캡처 도구가 앞 사진을 다시 쓴 것이면 버리고 계속 기다린다
                                string clipSig = DibPixelSig(rawDib);
                                if (IsRecentDuplicate(clipSig, true)) {
                                    Log("SnipMonitor: V23 dedup — identical to last accepted (stale). Discard, keep polling.");
                                    seqBefore = seqNow;
                                    try { Thread.Sleep(180); } catch { }
                                    continue;
                                }
                                // 대기열에 자리를 잡는 일과 중복 기록은 QueueAsyncSave가 같은 잠금 안에서 한다. 저장에 실패하면 기록도 지워 같은 장면을 다시 캡처할 수 있다
                                QueueAsyncSave(rawDib, basePathNoExt, clipSig);
                                snipCaptured = true;   // 가득 차서 버린 경우에도 QueueAsyncSave가 이미 알렸다
                                break;
                            }
                        }

                        // DIB를 얻지 못했을 때의 느린 길
                        ClipReadResult syncRes;   // 잠긴 클립보드를 기다리는 동안(최대 약 7초)에도 Esc와 종료를 듣는다
                        string realPath = ReadClipboardImageToPath(basePathNoExt, null, () => _escCancelRequested || IsShuttingDown, out syncRes);
                        if (realPath != null) {
                            AcceptSnipFile(realPath, "clipboard-sync");
                            snipCaptured = true;
                            break;
                        } else {
                            Log("ClipboardSnipMonitorWorkflow: SaveClipboardImageToPath returned null, retrying in next tick...");
                        }
                    }

                    if (superseded) break;   // 마지막 확인까지 끝났으니 새 F3에 넘긴다
                    Thread.Sleep(200);
                }

                if (!snipCaptured) FinishUncapturedSnip(myGen, shotSinceUtc, seqBefore);
            }
            catch (Exception ex) {
                Log("ClipboardSnipMonitorWorkflow Error: " + ex.ToString());
                PlaySound(false);
            }
            finally {
                _escCancelRequested = false;   // 다음 작업이 취소로 시작하지 않게
                Log("ClipboardSnipMonitorWorkflow [Finally]: Cleaning up workflow state...");
                IsWorkflowRunning = false;
                RefreshTray();
                Interlocked.Exchange(ref _isProcessing, GATE_FREE);   // 자리를 돌려주는 순간 감시도 끝난 것으로 보인다
                Log("ClipboardSnipMonitorWorkflow [Finally]: Done.");
            }
        }

        // 요청 번호(myGen)는 키를 누른 순간에 받는다. 스레드가 늦게 시작해도 다른 요청의 번호를 가져가지 않는다.
        // 앞선 감시가 있으면 마지막 확인을 끝내고 비켜 줄 때까지 기다린다. 기다리는 동안 더 새 F3가 오면 아무 안내 없이 끝낸다.
        // true = 작업 자리(GATE_SNIP)를 얻었다. 부른 쪽이 finally에서 돌려준다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static bool TryAcquireSnipGate(int myGen) {
            int waited = 0;
            while (Volatile.Read(ref _isProcessing) == GATE_SNIP && waited < 230) { if (IsStaleSnip(myGen)) return false; try { Thread.Sleep(10); } catch { } waited++; }   // 최대 약 2.3초(PC의 타이머에 따라 더 길 수 있음)
            if (IsStaleSnip(myGen)) { Log("ClipboardSnipMonitorWorkflow: gen=" + myGen + " superseded while waiting — exit quietly."); return false; }

            if (Interlocked.CompareExchange(ref _isProcessing, GATE_SNIP, GATE_FREE) != GATE_FREE) {
                // 여기서 막혔으면 F2나 F4가 진행 중이다. 보내는 중에는 캡처 창을 띄우지 않는다
                MarkSnipGaveUp(myGen);   // 로그를 쓰기 전에 먼저 알린다. 이 요청에 남겨질 값을 나중 요청이 받지 않게 한다
                Log("ClipboardSnipMonitorWorkflow [Abort]: Another workflow is still holding gate (gen=" + myGen + ").");
                ShowBalloon("지금은 캡처할 수 없습니다", "보내거나 모으는 중입니다. 끝난 뒤 다시 누르세요.", ToolTipIcon.Warning, 1000);
                return false;
            }
            if (IsStaleSnip(myGen)) {   // 자리를 얻은 직후 다시 확인한다. 더 새 요청이 있으면 그 요청이 받을 값과 클립보드를 건드리지 않는다
                Interlocked.Exchange(ref _isProcessing, GATE_FREE);
                Log("ClipboardSnipMonitorWorkflow: gen=" + myGen + " superseded at gate — exit quietly.");
                return false;
            }
            return true;
        }

        // 지우지 못해도 멈추지 않는다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static void ClearSnipClipboard() {
            try {
                if (ClearClipboardImages()) Log("ClipboardSnipMonitorWorkflow: Clipboard verified EMPTY of image formats.");
                else Log("[WARN] ClipboardSnipMonitorWorkflow: clear could not be verified — latency/content guard will reject stale.");
            } catch (Exception ex) {
                Log("ClipboardSnipMonitorWorkflow Clipboard Clear Fail: " + ex.Message);
            }
        }

        // 스크린샷 폴더의 새 파일을 한 번 찾아 받는다. true = 감시를 끝낸다(대기열이 가득 차 넣지 못했을 때도)
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static bool TryTakeScreenshot(string shotDir, DateTime shotSinceUtc, ref DateTime shotDirStamp, bool rescan, System.Collections.Generic.HashSet<string> shotSkip) {
            string shot = FindNewScreenshot(shotDir, shotSinceUtc, ref shotDirStamp, rescan, shotSkip);
            if (shot == null) return false;
            string shotBase = NewQueuePath();
            string shotSig; bool shotDup;
            string shotPath = ImportScreenshotFile(shot, shotBase, out shotSig, out shotDup);
            if (shotDup) {
                // 클립보드로 이미 받은 캡처의 파일이 늦게 생긴 것이다. 건너뛰고 이번 캡처를 계속 기다린다
                Log("SnipMonitor: screenshot file is a duplicate of an accepted snip (late file) — skip: " + Path.GetFileName(shot));
                RecordSnipOriginal(shot);
                try { shotSkip.Add(ShotKey(new FileInfo(shot))); } catch { }   // 기준 시각은 두고 이 파일만 뺀다. 같은 때 생긴 다른 파일을 놓치지 않게
                shotDirStamp = DateTime.MinValue;   // 다음 번에 남은 파일을 다시 찾는다
            } else if (shotPath != null) {
                Log("ClipboardSnipMonitorWorkflow: Detected NEW screenshot file: " + Path.GetFileName(shot));
                AcceptSnipFile(shotPath, "folder", shotSig);
                RecordSnipOriginal(shot);
                return true;
            } else {
                shotDirStamp = DateTime.MinValue;   // 아직 쓰는 중이거나 잠겨 있다. 다음 번에 다시 훑는다
            }
            return false;
        }

        // 사진 없이 끝났을 때: 취소, 새 F3에 넘기기, 시간 초과
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static void FinishUncapturedSnip(int myGen, DateTime shotSinceUtc, uint seqBefore) {
            if (_escCancelRequested)
                ShowBalloon("캡처를 취소했습니다", "", ToolTipIcon.Info, 800);
            else if (_snipGen != myGen) {
                LeaveSnipCarry(shotSinceUtc, seqBefore, myGen);   // 다음 감시가 이 캡처 창의 결과도 받게 한다
                Log("ClipboardSnipMonitorWorkflow: Superseded by newer F3 (gen=" + myGen + "→" + _snipGen + "). Gate released for handoff.");
            }
            else {
                Log("ClipboardSnipMonitorWorkflow: Polling timed out or cancelled by user.");
                // "F4로 바로 보내기"를 권하지 않는다. 대기열이 비면 F4가 클립보드를 보내는데, 이미 보낸 앞 사진일 수 있다
                ShowBalloon("캡처된 사진이 없습니다", "10초 동안 캡처하지 않아 끝냈습니다. 다시 캡처하세요.", ToolTipIcon.Warning, 2000);
                PlaySound(false);
            }
        }

        // Win+Shift+S를 보낸다. true = 하나라도 들어감. 일부만 들어가도 다시 보내지 않는다
        private static bool TriggerWindowsSnip() {
            try {
                Log("TriggerWindowsSnip: Simulating Win+Shift+S...");
                INPUT[] inputs = new INPUT[6];
                
                // 왼쪽 Win, 왼쪽 Shift, S
                inputs[0].type = INPUT_KEYBOARD; inputs[0].U.ki.wVk = 0x5B; inputs[0].U.ki.dwFlags = 0;
                inputs[1].type = INPUT_KEYBOARD; inputs[1].U.ki.wVk = 0x10; inputs[1].U.ki.dwFlags = 0;
                inputs[2].type = INPUT_KEYBOARD; inputs[2].U.ki.wVk = 0x53; inputs[2].U.ki.dwFlags = 0;

                inputs[3].type = INPUT_KEYBOARD; inputs[3].U.ki.wVk = 0x53; inputs[3].U.ki.dwFlags = KEYEVENTF_KEYUP;
                inputs[4].type = INPUT_KEYBOARD; inputs[4].U.ki.wVk = 0x10; inputs[4].U.ki.dwFlags = KEYEVENTF_KEYUP;
                inputs[5].type = INPUT_KEYBOARD; inputs[5].U.ki.wVk = 0x5B; inputs[5].U.ki.dwFlags = KEYEVENTF_KEYUP;

                uint n = SendInputsCount(inputs);
                if (n > 0) _lastSnipInjectTick = Environment.TickCount;
                Log(n == inputs.Length ? "TriggerWindowsSnip: Keystrokes injected." : n == 0 ? "TriggerWindowsSnip: no keystroke accepted — overlay not assumed open." : "TriggerWindowsSnip: keystrokes only partially accepted.");
                return n > 0;
            } catch (Exception ex) {
                Log("TriggerWindowsSnip Error: " + ex.Message);
                return false;
            } finally {
                try { ReleaseModifiers(); } catch { }
            }
        }

        // 저장이 끝난 파일을 대기열에 넣는다
        private static bool AcceptSnipFile(string realPath, string source, string sig = null) {   // true = 넣었음
            try { Thread.Sleep(FILE_SETTLE_MS); } catch { }
            int got = 0;
            lock (_accumLock) {
                if (_accumulatedImagePaths.Count >= MAX_QUEUE) {
                    Log("SnipMonitor: Queue cap (" + MAX_QUEUE + ") reached — snip discarded.");
                    ShowQueueFullNotice();
                    DeleteTempFile(realPath);
                } else {
                    _accumulatedImagePaths.Add(realPath);
                    RememberSig(sig);   // 넣는 일과 같은 잠금에서 적는다. 그사이 대기열이 비워지면 기록이 어긋난다
                    Log("Accumulated image from Snip (" + source + "): " + realPath);
                    got = _accumulatedImagePaths.Count;
                }
            }
            FinishFileAccumulation(got, realPath);
            return got > 0;
        }

        // 더 새 F3가 왔는가
        private static bool IsStaleSnip(int myGen) { return myGen != Volatile.Read(ref _snipGen); }

        private static void LeaveSnipCarry(DateTime sinceUtc, uint seq, int fromGen) {
            lock (_snipCarryLock) { _snipCarryGen = Volatile.Read(ref _snipGen); _snipCarryFromGen = fromGen; _snipCarrySeq = seq; _snipCarrySinceUtc = sinceUtc; }
        }

        private static void MarkSnipGaveUp(int gen) {
            int cur;
            do { cur = Volatile.Read(ref _snipGaveUpGen); if (gen <= cur) return; } while (Interlocked.CompareExchange(ref _snipGaveUpGen, gen, cur) != cur);
        }

        private static bool TakeSnipCarry(int myGen, out DateTime sinceUtc, out uint seq) {
            lock (_snipCarryLock) {
                // 받을 번호가 맞을 때만 한 번 쓰고, 맞지 않으면 버린다. 받을 요청이 조용히 밀려났으면 그다음 요청이 받는다(A→B→C).
                // 값을 남긴 뒤에 포기한 요청이 있으면 그 뒤의 F3는 새로 시작한 캡처이므로 받지 않는다.
                bool has = _snipCarrySinceUtc != DateTime.MinValue && _snipCarryGen <= myGen && Volatile.Read(ref _snipGaveUpGen) <= _snipCarryFromGen;
                sinceUtc = _snipCarrySinceUtc; seq = _snipCarrySeq;
                if (_snipCarrySinceUtc != DateTime.MinValue && !has)
                    Log("ClipboardSnipMonitorWorkflow: stale carry for gen=" + _snipCarryGen + " discarded (gen=" + myGen + ").");
                _snipCarrySinceUtc = DateTime.MinValue;
                return has;
            }
        }

        #endregion

        #region 07 스크린샷 폴더와 원본 정리
        // 역할: 스크린샷 폴더에서 새 캡처를 찾아 사본을 만들고, 가져온 원본을 12시간 뒤 지운다.
        // 주의: 기록에 적힌 파일만 지운다. 사용자가 직접 찍은 파일은 건드리지 않는다.

        private static string GetScreenshotDir() {
            if (!string.IsNullOrEmpty(ScreenshotDirOverride)) return Directory.Exists(ScreenshotDirOverride) ? ScreenshotDirOverride : null;
            IntPtr p = IntPtr.Zero;
            try {
                if (SHGetKnownFolderPath(FOLDERID_Screenshots, 0, IntPtr.Zero, out p) == 0) {   // OneDrive로 옮긴 폴더도 찾는다
                    string d = Marshal.PtrToStringUni(p);
                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) return d;
                }
            } catch { }
            finally { if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p); }
            return null;
        }

        // sinceUtc 뒤에 생긴 가장 새 사진. 폴더가 바뀐 때에만 훑는다(사진이 수천 장인 폴더가 있다). skip은 이번 감시에서 중복으로 확인한 파일
        private static string FindNewScreenshot(string dir, DateTime sinceUtc, ref DateTime dirStampUtc, bool force, System.Collections.Generic.HashSet<string> skip = null) {
            try {
                DateTime stamp = Directory.GetLastWriteTimeUtc(dir);
                if (!force && stamp == dirStampUtc) return null;
                dirStampUtc = stamp;
                FileInfo best = null;
                foreach (FileInfo f in new DirectoryInfo(dir).EnumerateFiles()) {
                    string ext = f.Extension.ToLowerInvariant();
                    if (ext != ".png" && ext != ".jpg" && ext != ".jpeg") continue;
                    if (f.CreationTimeUtc <= sinceUtc) continue;
                    if (skip != null && skip.Count > 0 && skip.Contains(ShotKey(f))) continue;
                    if (best == null || f.CreationTimeUtc > best.CreationTimeUtc) best = f;
                }
                return best == null ? null : best.FullName;
            } catch (Exception ex) {
                Log("FindNewScreenshot Error: " + ex.Message);
                return null;
            }
        }

        internal static string ShotKey(FileInfo f) { return f.FullName + "|" + f.LastWriteTimeUtc.Ticks; }

        // 원본은 대기열에 넣지 않는다. 대기열의 파일은 보내거나 비우면 지워지기 때문에 사본을 만든다. 쓰는 중이거나 잠긴 파일은 다시 시도한다.
        // sig = 픽셀 해시. dup = 이미 받은 사진과 같음(저장하지 않고 null)
        private static string ImportScreenshotFile(string srcPath, string basePathNoExt, out string sig, out bool dup) {
            sig = null; dup = false;
            string lastErr = null;
            for (int i = 0; i < 5; i++) {
                try {
                    byte[] bytes;
                    using (FileStream fs = OpenShared(srcPath)) {
                        if (fs.Length <= 0 || fs.Length > 50L * 1024 * 1024) throw new IOException("length=" + fs.Length);
                        bytes = new byte[fs.Length];
                        int read = 0;
                        while (read < bytes.Length) { int n = fs.Read(bytes, read, bytes.Length - read); if (n <= 0) break; read += n; }
                        if (read != bytes.Length) throw new IOException("short read");
                    }
                    using (MemoryStream ms = new MemoryStream(bytes))
                    using (Image img = Image.FromStream(ms)) {
                        sig = PixelSig(img);
                        if (IsRecentDuplicate(sig, false)) { dup = true; return null; }
                        string saved = SaveImageSmart(img, basePathNoExt);
                        if (saved != null) return saved;
                        lastErr = "SaveImageSmart null";
                    }
                } catch (Exception ex) { lastErr = ex.Message; }
                try { Thread.Sleep(60 + i * 40); } catch { }
            }
            Log("ImportScreenshotFile failed (" + lastErr + "): " + Path.GetFileName(srcPath));
            return null;
        }

        private static string SnipOriginalsPath { get { return Path.Combine(_appDataDir, "snip_originals.txt"); } }

        private static void RecordSnipOriginal(string path) {
            if (!AutoShotName.IsMatch(Path.GetFileName(path))) return;   // 캡처 도구가 지은 이름일 때만 12시간 뒤 정리한다
            try {
                long created = File.GetCreationTimeUtc(path).Ticks;
                lock (_snipOrigLock) File.AppendAllText(SnipOriginalsPath, created + "|" + DateTime.UtcNow.Ticks + "|" + path + "\r\n");
            } catch (Exception ex) { Log("RecordSnipOriginal Error: " + ex.Message); }
        }

        // F3로 받은 스크린샷 원본 가운데 12시간이 지난 것을 지운다. 우리가 적어 둔 파일이고 만든 시각도 같을 때만 지운다
        private static void PurgeSnipOriginals() {
            try {
                lock (_snipOrigLock) {
                    string listPath = SnipOriginalsPath;
                    if (!File.Exists(listPath)) return;
                    string[] lines = File.ReadAllLines(listPath);
                    var keep = new System.Collections.Generic.List<string>();
                    long cutoff = (DateTime.UtcNow - SNIP_ORIGINAL_TTL).Ticks;
                    int deleted = 0;
                    foreach (string line in lines) {
                        string[] p = line.Split(new char[] { '|' }, 3);
                        long created, imported;
                        if (p.Length < 3 || !long.TryParse(p[0], out created) || !long.TryParse(p[1], out imported)) continue;   // 읽을 수 없는 줄은 버린다
                        if (imported > cutoff) { keep.Add(line); continue; }
                        try {
                            if (File.Exists(p[2]) && File.GetCreationTimeUtc(p[2]).Ticks == created) { File.Delete(p[2]); deleted++; }
                        } catch (IOException) { keep.Add(line); continue; }   // 잠겨 있으면 다음에
                        catch (UnauthorizedAccessException) { keep.Add(line); continue; }
                    }
                    if (keep.Count == lines.Length) return;
                    string tmp = listPath + ".tmp";
                    File.WriteAllLines(tmp, keep.ToArray());
                    File.Copy(tmp, listPath, true);
                    try { File.Delete(tmp); } catch { }
                    if (deleted > 0) Log("PurgeSnipOriginals: deleted " + deleted + " original screenshot(s) older than 12h.");
                }
            } catch (Exception ex) { Log("PurgeSnipOriginals Error: " + ex.Message); }
        }

        #endregion

        #region 08 같은 캡처 거르기
        // 역할: 캡처 도구가 다시 쓴 앞 사진과 늦게 생긴 파일을 픽셀로 비교해 거른다.
        // 주의: 대기열에 넣는 일과 기록은 _accumLock 안에서 함께 한다.

        private static bool IsRecentDuplicate(string sig, bool fromClipboard) {   // 최근에 받은 사진과 픽셀이 같은가
            if (sig == null) return false;
            lock (_dedupLock) {
                DateTime now = DateTime.UtcNow;
                foreach (SigEntry e in _recentSigs)
                    if (e.Sig == sig && (!e.Cleared || (fromClipboard && now - e.AtUtc < STALE_REWRITE_WINDOW))) return true;
                return false;
            }
        }

        private static SigEntry RememberSig(string sig) {   // 받아들인 사진만 적는다
            if (sig == null) return null;
            SigEntry entry = new SigEntry { Sig = sig, AtUtc = DateTime.UtcNow };
            lock (_dedupLock) {
                _recentSigs.RemoveAll(e => e.Sig == sig);
                _recentSigs.Add(entry);
                while (_recentSigs.Count > DEDUP_RING) _recentSigs.RemoveAt(0);
            }
            return entry;
        }

        // 내가 적은 기록만 지운다. 그사이 다른 것으로 바뀌었으면 그대로 둔다
        private static void ForgetSig(SigEntry entry) {
            if (entry == null) return;
            lock (_dedupLock) _recentSigs.Remove(entry);
        }

        public static void ResetDedupCache() {   // 대기열을 비웠을 때 부른다. 클립보드 15초 규칙만 남는다
            lock (_dedupLock) { foreach (SigEntry e in _recentSigs) e.Cleared = true; }
        }

        private static string PixelSig(Image img) {
            Bitmap b = img as Bitmap;
            if (b == null || b.Width <= 0 || b.Height <= 0) return null;
            int w = b.Width, h = b.Height;
            System.Drawing.Imaging.BitmapData d = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try {
                using (var sha = System.Security.Cryptography.SHA256.Create()) {
                    byte[] row = new byte[w * 3];   // 줄 끝의 채움 바이트는 해시에 넣지 않는다
                    for (int y = 0; y < h; y++) {
                        Marshal.Copy(IntPtr.Add(d.Scan0, y * d.Stride), row, 0, row.Length);
                        sha.TransformBlock(row, 0, row.Length, null, 0);
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    return w + "x" + h + ":" + Convert.ToBase64String(sha.Hash);
                }
            } finally { b.UnlockBits(d); }
        }

        private static string DibPixelSig(byte[] dib) {
            try {
                using (MemoryStream ms = DibToBmpStream(dib))
                using (Image img = Image.FromStream(ms)) return PixelSig(img);
            } catch (Exception ex) { Log("DibPixelSig failed: " + ex.Message); return null; }
        }

        #endregion

        #region 09 클립보드 읽기와 시험용 차단
        // 역할: 클립보드에서 사진을 읽는다. 시험 빌드에서 실제 클립보드를 막는 자리도 여기 있다.
        // 시작점: ReadClipboardImageToPath(빈 대기열의 F4, DIB를 얻지 못한 F2와 F3), ExtractClipboardDIBToMemory(빠른 길)

        // 클립보드를 읽지 못한 이유. F2와 빈 대기열의 F4가 안내를 다르게 한다
        internal enum ClipReadResult { Ok, Cancelled, Locked, NoImage, ReadFailed }

        // onLongWait은 첫 10번을 모두 열지 못했을 때 한 번 부른다. 열고 나서 실패한 것을 잠김으로 알리지 않는다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static string ReadClipboardImageToPath(string basePathNoExt, Action onLongWait, Func<bool> cancelled, out ClipReadResult result) {
            result = ClipReadResult.ReadFailed;
            bool everOpened = false;
            ClipReadResult lastFail = ClipReadResult.ReadFailed;
            try {
                if (!WaitForClipboardImage(cancelled, out result)) return null;

                for (int cycle = 0; cycle < 5; cycle++) {
                    bool stop;
                    if (!OpenClipboardForRead(cancelled, out stop)) {
                        if (stop) { result = ClipReadResult.Cancelled; return null; }
                        Log("SaveImageToPath: Clipboard locked (cycle " + cycle + ")");
                        if (cycle == 0 && onLongWait != null) { try { onLongWait(); } catch { } }
                        continue;
                    }
                    everOpened = true;

                    byte[] rawDIB = null;
                    IntPtr hCopy = IntPtr.Zero;
                    try {
#if PASTES_TEST
                        if (TestClipRead != null) {
                            rawDIB = TestClipRead();
                            if (rawDIB == null) { lastFail = ClipReadResult.NoImage; continue; }
                        } else {
#endif
                        if (!ClipHasImage()) {
                            Log("SaveImageToPath: No image format (lost between pre-check and open)");
                            lastFail = ClipReadResult.NoImage;
                            continue;
                        }

                        rawDIB = ReadOpenClipboardDib();
                        if (rawDIB == null && !CopyOpenClipboardBitmap(out hCopy)) continue;
#if PASTES_TEST
                        }
#endif
                    } finally {
                        ClipClose();
                    }

                    if (rawDIB != null) {
                        try {
                            using (MemoryStream ms = DibToBmpStream(rawDIB)) {
                                using (Image img = Image.FromStream(ms)) {
                                    string realPath = SaveImageSmart(img, basePathNoExt);
                                    if (realPath != null) {
                                        Log("SaveImageToPath: Success (Sandbox Deep Copy - Smart)");
                                        return FinishClipRead(realPath, cancelled, out result);
                                    }
                                }
                            }
                        } catch (Exception ex) {
                            Log("SaveImageToPath Sandbox DIB Parse failed: " + ex.Message);
                            if (ex is AccessViolationException) { Log("SaveImageToPath: AV during DIB save — aborting."); result = ClipReadResult.ReadFailed; return null; }
                        }
                        lastFail = ClipReadResult.ReadFailed;
                    }

                    if (hCopy != IntPtr.Zero) {
                        try {
                            IntPtr pBitmap = IntPtr.Zero;
                            int gdipRes = GdipCreateBitmapFromHBITMAP(hCopy, IntPtr.Zero, out pBitmap);
                            if (gdipRes == 0 && pBitmap != IntPtr.Zero) {
                                try {
                                    using (Image tempImg = Image.FromHbitmap(hCopy)) {
                                        string realPath = SaveImageSmart(tempImg, basePathNoExt);
                                        if (realPath != null) {
                                            Log("SaveImageToPath: Success (Native GDI+ - Smart)");
                                            return FinishClipRead(realPath, cancelled, out result);
                                        }
                                    }
                                } finally { GdipDisposeImage(pBitmap); }
                            } else if (pBitmap != IntPtr.Zero) {
                                GdipDisposeImage(pBitmap);
                            }
                        } catch (Exception ex) {
                            Log("SaveImageToPath GDI+ error: " + ex.Message);
                            if (ex is AccessViolationException) { Log("SaveImageToPath: AV during GDI+ save — aborting."); result = ClipReadResult.ReadFailed; return null; }
                        } finally {
                            DeleteObject(hCopy);
                        }
                        lastFail = ClipReadResult.ReadFailed;
                    }

                    bool skipDotNet = false;
#if PASTES_TEST
                    skipDotNet = TestClipRead != null;   // 시험에서는 실제 클립보드(.NET API)를 읽지 않는다
#endif
                    if (!skipDotNet) {
                        Log("SaveImageToPath: Native failed, trying .NET fallback...");
                        string fbPath = SaveClipboardImageDotNetToPath(basePathNoExt);
                        if (fbPath != null) return FinishClipRead(fbPath, cancelled, out result);
                    }

                    Log("SaveImageToPath: Cycle failed, waiting for next cycle...");
                    Thread.Sleep(500);
                }

                Log("SaveImageToPath: All cycles failed.");
                result = everOpened ? lastFail : ClipReadResult.Locked;
                if (cancelled != null && cancelled()) result = ClipReadResult.Cancelled;   // 마지막으로 기다리는 동안의 Esc도 취소다
                return null;
            } catch (Exception ex) {
                Log("SaveImageToPath Critical Crash Caught: " + ex.Message);
                result = ClipReadResult.ReadFailed;
                return null;
            }
        }

        // 사진이 올라올 때까지 최대 0.5초
        private static bool WaitForClipboardImage(Func<bool> cancelled, out ClipReadResult result) {
            result = ClipReadResult.ReadFailed;
            for (int preCheck = 0; preCheck < 5; preCheck++) {
                if (ClipHasImage()) return true;
                if (cancelled != null && cancelled()) { result = ClipReadResult.Cancelled; return false; }
                Thread.Sleep(100);
            }
            Log("SaveImageToPath: No image in clipboard (pre-check)"); result = ClipReadResult.NoImage;
            return false;
        }

        // 열 번 열어 본다. stop = 기다리는 동안 취소됐다
        private static bool OpenClipboardForRead(Func<bool> cancelled, out bool stop) {
            stop = false;
            for (int i = 0; i < 10; i++) {
                if (cancelled != null && cancelled()) { Log("SaveImageToPath: cancelled while waiting."); stop = true; return false; }
                if (ClipOpen()) return true;
                Thread.Sleep(50 + i * 20);
            }
            return false;
        }

        // 클립보드를 연 상태에서 CF_DIB를 메모리에 복사한다. 없으면 null
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static byte[] ReadOpenClipboardDib() {
            byte[] rawDIB = null;
            IntPtr hDib = GetClipboardData(CF_DIB);
            if (hDib != IntPtr.Zero) {
                int size = (int)GlobalSize(hDib);
                if (size > 0 && size < 100 * 1024 * 1024) {
                    IntPtr pDib = GlobalLock(hDib);
                    if (pDib != IntPtr.Zero) {
                        try {
                            rawDIB = new byte[size];
                            Marshal.Copy(pDib, rawDIB, 0, size);
                            Log("SaveImageToPath: DIB raw bytes copied (" + size + " bytes).");
                        } finally { GlobalUnlock(hDib); }
                    }
                }
            }
            return rawDIB;
        }

        // CF_DIB가 없을 때 CF_BITMAP을 복사한다. false = 쓸 수 없는 그림이라 이번 차례는 .NET으로도 읽지 않는다. 복사만 실패하면 true에 빈 hCopy
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static bool CopyOpenClipboardBitmap(out IntPtr hCopy) {
            hCopy = IntPtr.Zero;
            IntPtr hBitmap = GetClipboardData(CF_BITMAP);
            if (hBitmap == IntPtr.Zero) { Log("SaveImageToPath: Null handle"); return false; }

            BITMAP bmpInfo;
            int objSize = GetObject(hBitmap, Marshal.SizeOf(typeof(BITMAP)), out bmpInfo);
            if (objSize == 0) {
                Log("SaveImageToPath: GetObject failed — invalid/dummy bitmap handle");
                return false;
            }
            if (bmpInfo.bmWidth <= 0 || bmpInfo.bmHeight <= 0 ||
                bmpInfo.bmWidth > 20000 || bmpInfo.bmHeight > 20000) {
                Log(string.Format("SaveImageToPath: Suspicious bitmap dimensions: {0}x{1}", bmpInfo.bmWidth, bmpInfo.bmHeight));
                return false;
            }
            if (bmpInfo.bmBitsPixel == 0 || bmpInfo.bmPlanes == 0) {
                Log("SaveImageToPath: Invalid bitmap format (bpp=0 or planes=0)");
                return false;
            }
            Log(string.Format("SaveImageToPath: Bitmap validated: {0}x{1}, {2}bpp", bmpInfo.bmWidth, bmpInfo.bmHeight, bmpInfo.bmBitsPixel));

            try {
                hCopy = CopyImage(hBitmap, IMAGE_BITMAP, 0, 0, LR_CREATEDIBSECTION);
            } catch {
                Log("SaveImageToPath: CopyImage crashed — security SW blocking pixel access");
                hCopy = IntPtr.Zero;
            }
            return true;
        }

        private static string SaveClipboardImageDotNetToPath(string basePathNoExt) {
            for (int i = 0; i < 3; i++) {
                try {
                    if (Clipboard.ContainsImage()) {
                        using (Image img = Clipboard.GetImage()) {
                            if (img != null) {
                                string realPath = SaveImageSmart(img, basePathNoExt);
                                if (realPath != null) {
                                    Log("SaveImageToPath: Success (.NET fallback - Smart)");
                                    return realPath;
                                }
                            }
                        }
                    }
                } catch (Exception ex) {
                    if (ex is AccessViolationException) { Log("SaveClipboardImageDotNetToPath: AV absorbed — aborting."); return null; }
                }
                Thread.Sleep(100);
            }
            return null;
        }

        // 클립보드의 사진을 메모리로만 빠르게 옮긴다. 파일 저장은 뒤에서 한다. null이면 느린 길(ReadClipboardImageToPath)로 간다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static byte[] ExtractClipboardDIBToMemory() {
            GuardExternal("clipboard DIB read");
            // 다섯 번, 모두 0.4초쯤. 더 기다리면 F3가 늦어진다
            bool opened = false;
            for (int i = 0; i < 5; i++) {
                if (OpenClipboard(IntPtr.Zero)) { opened = true; break; }
                Thread.Sleep(40 + i * 20);
            }
            if (!opened) return null;
            try {
                IntPtr hDib = GetClipboardData(CF_DIB);
                if (hDib != IntPtr.Zero) {
                    long sizeL = (long)(ulong)GlobalSize(hDib);
                    if (sizeL > 0 && sizeL < 50 * 1024 * 1024) {
                        IntPtr pDib = GlobalLock(hDib);
                        if (pDib != IntPtr.Zero) {
                            try {
                                byte[] rawDIB = new byte[(int)sizeL];
                                Marshal.Copy(pDib, rawDIB, 0, (int)sizeL);
                                return rawDIB;
                            } finally { GlobalUnlock(hDib); }
                        }
                    }
                }
            } catch (Exception ex) {
                if (ex is AccessViolationException) Log("ExtractClipboardDIBToMemory: AV absorbed — failed to read clipboard DIB.");
                else Log("ExtractClipboardDIBToMemory Error: " + ex.Message);
            } finally {
                CloseClipboard();
            }
            return null;
        }

        // 읽은 뒤에도 취소를 확인한다. 취소면 방금 만든 임시 파일만 지운다
        private static string FinishClipRead(string realPath, Func<bool> cancelled, out ClipReadResult result) {
            if (cancelled != null && cancelled()) {
                DeleteTempFile(realPath);
                Log("SaveImageToPath: cancelled after read — temp removed.");
                result = ClipReadResult.Cancelled;
                return null;
            }
            result = ClipReadResult.Ok;
            return realPath;
        }

        // F2와 빈 대기열의 F4가 읽은 사진을 넣기 전에 취소를 확인한다. F3는 읽는 동안에만 확인한다
        private static void DropIfCancelled(ref string path, ref ClipReadResult result) {
            if (path == null || !_escCancelRequested) return;
            DeleteTempFile(path);
            path = null; result = ClipReadResult.Cancelled;
        }

        // Esc로 취소할 수 있다는 말은 넣지 않는다. 앞 창이 Esc에 어떻게 반응하는지 확인하지 못했다
        private static void ShowClipWaitNotice() {
            ShowBalloon("클립보드를 기다리는 중", "다른 프로그램이 클립보드를 쓰고 있습니다", ToolTipIcon.Info, 1500);
        }

        private static void ShowClipReadFailure(ClipReadResult r, string action, string noImageTitle, string noImageText) {
            if (r == ClipReadResult.Cancelled)
                ShowBalloon(action + "을 취소했습니다", "모아 둔 사진은 그대로입니다.", ToolTipIcon.Warning, 1500);
            else if (r == ClipReadResult.Locked)
                ShowBalloon("클립보드를 열지 못했습니다", "잠시 뒤 다시 누르세요.", ToolTipIcon.Warning, 2000);
            else if (r == ClipReadResult.NoImage)
                ShowBalloon(noImageTitle, noImageText, ToolTipIcon.Warning, 1200);
            else
                ShowBalloon("복사한 사진을 읽지 못했습니다", "다시 복사한 뒤 누르세요.", ToolTipIcon.Warning, 1500);
        }

        // 클립보드의 사진을 지우고 정말 지워졌는지 확인한다. 최대 두 번
        internal static bool ClearClipboardImages() {
            for (int ci = 0; ci < 2; ci++) {
                if (ClipOpen()) {
                    try { ClipEmpty(); } finally { ClipClose(); }
                    if (!ClipHasImage()) return true;
                }
                if (ci == 0) try { Thread.Sleep(25); } catch { }
            }
            return false;
        }

        private static bool ClipHasImage() {
#if PASTES_TEST
            CheckClipHooks();
            if (TestClipHasImage != null) return TestClipHasImage();
#endif
            return IsClipboardFormatAvailable(CF_BITMAP) || IsClipboardFormatAvailable(CF_DIB);
        }

        private static bool ClipOpen() {
#if PASTES_TEST
            CheckClipHooks();
            if (TestClipOpen != null) return TestClipOpen();
#endif
            return OpenClipboard(IntPtr.Zero);
        }

        private static void ClipClose() {
#if PASTES_TEST
            if (TestClipOpen != null) return;
#endif
            GuardExternal("CloseClipboard");
            CloseClipboard();
        }

        private static void ClipEmpty() {
#if PASTES_TEST
            if (TestClipOpen != null) return;   // 가짜 클립보드에는 비울 것이 없다
#endif
            GuardExternal("EmptyClipboard");
            EmptyClipboard();
        }

        // 실제 클립보드나 키 입력을 건드리기 직전에 부른다. 시험 빌드에서는 예외를 던져 막고, 운영 빌드에서는 아무 일도 하지 않는다
        internal static void GuardExternal(string what) {
#if PASTES_TEST
            if (TestNoExternal) { lock (TestBlocked) TestBlocked.Add(what); throw new InvalidOperationException("test build: " + what + " blocked"); }
#endif
        }

#if PASTES_TEST
        // 시험에서 가짜 함수를 일부만 넣으면 실제 클립보드로 내려가므로 바로 멈춘다
        private static void CheckClipHooks() {
            bool any = TestClipHasImage != null || TestClipOpen != null || TestClipRead != null;
            bool all = TestClipHasImage != null && TestClipOpen != null && TestClipRead != null;
            if (any && !all) throw new InvalidOperationException("partial test clipboard hooks");
            if (!any) GuardExternal("clipboard read (no hooks)");
        }
#endif

        #endregion

        #region 10 이미지 검사와 저장
        // 역할: 읽은 사진을 검사하고 PNG나 JPEG로 저장한다.
        // 시작점: QueueAsyncSave(자리를 먼저 잡고 뒤에서 저장), SaveImageSmart
        // 주의: 저장이 끝나면 대기열을 고친 뒤에 _pendingSavesAtomic을 줄인다.

        // 자리를 먼저 잡아 순서를 지키고 저장은 뒤에서 한다. true = 자리를 잡았음(저장 성공은 아님)
        public static bool QueueAsyncSave(byte[] rawDIB, string basePathNoExt, string sig = null, Func<bool> cancelled = null) {
            if (rawDIB == null) return false;

            Interlocked.Increment(ref _pendingSavesAtomic);

            SigEntry sigEntry = null;
            lock (_accumLock) {
                if (cancelled != null && cancelled()) {   // 자리를 잡기 직전의 취소. 기다리는 저장 수를 한 번 되돌린다
                    Interlocked.Decrement(ref _pendingSavesAtomic);
                    return false;
                }
                if (_accumulatedImagePaths.Count < MAX_QUEUE) {
                    _accumulatedImagePaths.Add(basePathNoExt);   // 저장이 끝날 때까지는 확장자 없는 이름으로 자리를 잡는다
                    // 중복 기록도 같은 잠금 안에서 적는다. 잠금 순서는 언제나 _accumLock 다음 _dedupLock
                    sigEntry = RememberSig(sig);
                } else {
                    Interlocked.Decrement(ref _pendingSavesAtomic);
                    Log("QueueAsyncSave: Queue cap (" + MAX_QUEUE + ") reached — image discarded.");
                    ShowQueueFullNotice();
                    PlaySound(false);
                    return false;
                }
            }
            
            try {
                Task.Run(() => RunAsyncSave(rawDIB, basePathNoExt, sigEntry));
            } catch (Exception ex) {
                // 저장 작업을 시작하지 못했다. 자리, 중복 기록, 기다리는 수를 한 번씩 되돌린다
                lock (_accumLock) { _accumulatedImagePaths.Remove(basePathNoExt); }
                ForgetSig(sigEntry);
                Interlocked.Decrement(ref _pendingSavesAtomic);
                Log("QueueAsyncSave: schedule failed: " + ex.Message);
                ShowSaveFailedNotice();
                return false;
            }

            // 아이콘은 저장 작업을 맡긴 뒤에 바꾼다. 종료 중에 오류가 나도 위의 처리가 끊기지 않게
            RefreshSaveViews();
            return true;
        }

        // QueueAsyncSave가 맡긴 저장 한 건. 끝나면 자리 이름을 파일 이름으로 바꾸고, 실패하면 자리를 뺀다
        private static void RunAsyncSave(byte[] rawDIB, string basePathNoExt, SigEntry sigEntry) {
            bool acquired = false;
            string realPath = null;
            try {
                _saveSemaphore.Wait();
                acquired = true;
                realPath = SaveDIBBytesToDisk(rawDIB, basePathNoExt);
            } catch (Exception ex) {
                Log("Async Save Disk Error: " + ex.Message);
            } finally {
                if (acquired) _saveSemaphore.Release();
                // 기다리는 저장 수는 대기열을 고친 뒤에 줄인다. 먼저 줄이면 F4가 저장이 끝난 줄 알고 이 사진을 빼고 보낼 수 있다
                if (realPath == null) {
                    lock (_accumLock) { if (_accumulatedImagePaths.Remove(basePathNoExt)) _saveFailed.Add(basePathNoExt); }
                    ForgetSig(sigEntry);   // 같은 장면을 다시 캡처할 수 있게 한다
                    Interlocked.Decrement(ref _pendingSavesAtomic);
                    PersistEmergencyQueue();
                    ShowSaveFailedNotice();
                    PlaySound(false);
                } else {
                    bool alive = false; int gotCount = 0;
                    lock (_accumLock) {
                        int idx = _accumulatedImagePaths.IndexOf(basePathNoExt);
                        if (idx >= 0) {
                            _accumulatedImagePaths[idx] = realPath;
                            alive = true; gotCount = _accumulatedImagePaths.Count;
                        } else {
                            // 저장하는 사이에 지워졌거나 비워진 사진이다
                            DeleteTempFile(realPath);
                        }
                    }
                    Interlocked.Decrement(ref _pendingSavesAtomic);
                    PersistEmergencyQueue();
                    if (alive) { PlaySound(true); NoticeGotDib(gotCount, basePathNoExt, rawDIB); }   // 대기열에 남아 있을 때만 알린다
                }

                RefreshSaveViews();
            }
        }

        private static void RefreshSaveViews() { try { RefreshDashboard(); RefreshTray(); } catch { } }

        // PNG로 저장하되, UseJpeg이고 PNG가 크면(픽셀당 1.5바이트 이상) JPEG로 저장한다. 돌려주는 값은 확장자가 붙은 경로, 실패하면 null
        private static string SaveImageSmart(Image img, string basePathNoExt) {
            if (img == null) return null;
            if (img.Width <= 0 || img.Height <= 0) return null;
            try {
                if (!UseJpeg) {
                    string pathPng = basePathNoExt + ".png";
                    DeleteTempFile(pathPng);
                    img.Save(pathPng, ImageFormat.Png);
                    return pathPng;
                }

                using (MemoryStream pngMs = new MemoryStream()) {
                    img.Save(pngMs, ImageFormat.Png);
                    double bpp = (double)pngMs.Length / ((double)img.Width * img.Height);

                    if (bpp < 1.5) {
                        string pathPng = basePathNoExt + ".png";
                        DeleteTempFile(pathPng);
                        File.WriteAllBytes(pathPng, pngMs.ToArray());
                        return pathPng;
                    } else {
                        string pathJpg = basePathNoExt + ".jpg";
                        DeleteTempFile(pathJpg);
                        SaveJpegFile(img, pathJpg);
                        return pathJpg;
                    }
                }
            } catch (Exception ex) {
                Log("SaveImageSmart failed: " + ex.Message);
                return null;
            }
        }

        private static void SaveJpegFile(Image img, string path) {
            ImageCodecInfo jpgEncoder = GetEncoder(ImageFormat.Jpeg);
            if (jpgEncoder == null) { img.Save(path, ImageFormat.Jpeg); return; }
            using (EncoderParameters encParams = new EncoderParameters(1)) {
                encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 100L);
                img.Save(path, jpgEncoder, encParams);
            }
        }

        private static string SaveDIBBytesToDisk(byte[] rawDIB, string basePathNoExt) {
            try {
                using (MemoryStream ms = DibToBmpStream(rawDIB)) {
                    using (Image img = Image.FromStream(ms)) {
                        return SaveImageSmart(img, basePathNoExt);
                    }
                }
            } catch (Exception ex) {
                Log("SaveDIBBytesToDisk failed: " + ex.Message);
                return null;
            }
        }

        // CF_DIB 앞에 BMP 파일 머리(14바이트)를 붙인다
        private static MemoryStream DibToBmpStream(byte[] rawDIB) {
            int offset = DibHeaderOffset(rawDIB);
            byte[] header = new byte[14];
            header[0] = 0x42; header[1] = 0x4D;
            BitConverter.GetBytes(rawDIB.Length + 14).CopyTo(header, 2);
            BitConverter.GetBytes(offset).CopyTo(header, 10);
            MemoryStream ms = new MemoryStream(rawDIB.Length + 14);
            ms.Write(header, 0, 14);
            ms.Write(rawDIB, 0, rawDIB.Length);
            ms.Position = 0;
            return ms;
        }

        // 픽셀이 시작하는 자리(BMP 파일 기준). 색 마스크는 40바이트 머리에서만 뒤에 따로 붙고, V4와 V5는 머리 안에 있다.
        // 모르는 형식과 잘린 자료는 짐작하지 않고 거절한다.
        private static int DibHeaderOffset(byte[] rawDIB) {
            if (rawDIB == null || rawDIB.Length < 40) throw new ArgumentException("DIB too short");
            int biSize = BitConverter.ToInt32(rawDIB, 0);
            if (biSize != 40 && biSize != 108 && biSize != 124) throw new ArgumentException("unsupported DIB header size " + biSize);
            int width = BitConverter.ToInt32(rawDIB, 4), height = BitConverter.ToInt32(rawDIB, 8);
            short biBitCount = BitConverter.ToInt16(rawDIB, 14);
            int compression = BitConverter.ToInt32(rawDIB, 16);
            int clrUsed = BitConverter.ToInt32(rawDIB, 32);
            if (compression != 0 && compression != 1 && compression != 2 && compression != 3 && compression != 6)
                throw new ArgumentException("unsupported DIB compression " + compression);
            short planes = BitConverter.ToInt16(rawDIB, 12);
            int sizeImage = BitConverter.ToInt32(rawDIB, 20);
            if (width <= 0 || height == 0 || clrUsed < 0 || clrUsed > 256) throw new ArgumentException("invalid DIB dimensions/colors");
            if (planes != 1) throw new ArgumentException("DIB planes " + planes);
            if (biBitCount != 1 && biBitCount != 4 && biBitCount != 8 && biBitCount != 16 && biBitCount != 24 && biBitCount != 32)
                throw new ArgumentException("unsupported DIB bit count " + biBitCount);
            if ((compression == 1 && biBitCount != 8) || (compression == 2 && biBitCount != 4)
                || ((compression == 3 || compression == 6) && biBitCount != 16 && biBitCount != 32)
                || ((compression == 1 || compression == 2) && height < 0))
                throw new ArgumentException("DIB compression/bit count mismatch");
            if (biBitCount <= 8 && clrUsed > (1 << biBitCount)) throw new ArgumentException("DIB color table larger than bit depth");
            int masks = biSize == 40 ? (compression == 3 ? 12 : compression == 6 ? 16 : 0) : 0;
            int colors = biBitCount <= 8 ? (clrUsed > 0 ? clrUsed : 1 << biBitCount) : clrUsed;
            int pixelStart = biSize + masks + colors * 4;
            if (pixelStart > rawDIB.Length) throw new ArgumentException("truncated DIB header/table");
            long pixelBytes;
            if (compression == 1 || compression == 2) {
                // RLE는 적힌 길이를 믿되 0이면 거절한다
                if (sizeImage <= 0) throw new ArgumentException("RLE DIB without size");
                pixelBytes = sizeImage;
            } else {
                long rowBytes = ((long)width * biBitCount + 31) / 32 * 4;
                long rows = Math.Abs((long)height);
                if (rowBytes <= 0 || rows > (rawDIB.Length - pixelStart) / rowBytes) throw new ArgumentException("truncated DIB");   // 나눗셈으로 비교해 자릿수 넘침을 피한다
                pixelBytes = rowBytes * rows;
            }
            if (pixelStart + pixelBytes > rawDIB.Length) throw new ArgumentException("truncated DIB");
            if (biSize == 124) {   // 색 프로필이 자료 안에 있고 픽셀과 겹치지 않아야 한다
                uint profData = BitConverter.ToUInt32(rawDIB, 112), profSize = BitConverter.ToUInt32(rawDIB, 116);
                uint csType = BitConverter.ToUInt32(rawDIB, 56);   // 'LINK'나 'MBED'일 때만 프로필 값이 뜻이 있다
                bool hasProfile = csType == 0x4C494E4B || csType == 0x4D424544;
                if (hasProfile && profSize > 0) {
                    long pEnd = (long)profData + profSize;
                    if (profData < biSize || pEnd > rawDIB.Length || (profData < pixelStart + pixelBytes && pEnd > pixelStart))
                        throw new ArgumentException("invalid V5 profile range");
                }
            }
            return 14 + pixelStart;
        }

        // 대기열에 넣을 사진의 자리 이름. 저장이 끝나면 .png나 .jpg가 붙는다
        private static string NewQueuePath() { return Path.Combine(_pastesTmpDir, string.Format("pastes_accumulated_{0}", Guid.NewGuid().ToString("N"))); }

        // 저장이 끝나지 않은 자리인가
        private static bool IsSavingPath(string path) { return Path.GetExtension(path).Length == 0; }

        // 자리 이름으로도, 저장이 끝난 이름으로도 같은 사진을 찾는다
        private static string[] PhotoPathCandidates(string path) { return new string[] { path, path + ".png", path + ".jpg" }; }

        // 읽는 동안에도 다른 쪽이 쓰거나 지울 수 있게 연다
        private static FileStream OpenShared(string path) { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }

        // 쓰지 않게 된 임시 파일을 한 번만 지워 본다. 잠금 안에서도 부르므로 기다리지 않는다
        private static void DeleteTempFile(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

        private static ImageCodecInfo GetEncoder(ImageFormat format) {
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageDecoders();
            foreach (ImageCodecInfo codec in codecs) {
                if (codec.FormatID == format.Guid) {
                    return codec;
                }
            }
            return null;
        }

        public static bool IsValidImageSignature(byte[] bytes) {
            if (bytes == null || bytes.Length < 4) return false;
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true; // PNG
            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return true; // JPEG
            if (bytes[0] == 0x42 && bytes[1] == 0x4D) return true; // BMP
            if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return true; // GIF
            return false;
        }

        #endregion

        #region 11 F4 전송 흐름과 결과 안내
        // 역할: F4 전송의 순서, 보낼 사진 정하기, 결과 안내.
        // 시작점: SendBatchWorkflow
        // 주의: 카카오톡으로 보내는 부분은 12, 휴대폰 연결로 보내는 부분은 13에 있다. 작업 자리는 여기서 얻고 여기서 돌려준다.

        // F4. 보낸 것으로 판단한 때에만 대기열에서 뺀다. 도중에 오류가 나면 사진을 남긴다.
        // 두 보호 속성은 클립보드나 창 호출에서 난 메모리 접근 오류를 잡아 프로그램이 꺼지지 않게 한다.
        // _wfOk와 _sentPaths는 ref로 넘긴다. 보낸 뒤 안내하다 오류가 나도 정리는 보낸 것으로 해야 한다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static void SendBatchWorkflow(IntPtr fg) {   // fg = 키를 받은 순간 앞에 있던 창. 저장을 기다리는 동안 다른 대화방을 눌러도 그 방으로 보내지 않는다
            // 작업 자리를 가장 먼저 얻는다. F4를 연달아 눌러도 클립보드를 두 번 읽지 않는다
            if (Interlocked.CompareExchange(ref _isProcessing, GATE_WORK, GATE_FREE) != GATE_FREE) return;
            DateTime _pressAt = DateTime.Now;   // 저장을 기다린 시간은 10장 확인의 1.5초에 넣지 않는다
            bool _wfOk = false;
            SendReport _rep = new SendReport();
            bool _quietExit = false;   // 이미 안내하고 끝냄(취소, 확인 대기, 사진 없음). 실패 기록을 남기지 않는다
            Stopwatch workflowSw = Stopwatch.StartNew();
            System.Collections.Generic.List<string> _scope = null;
            System.Collections.Generic.List<string> _sentPaths = null;   // 실제로 보낸 파일. 정리, 복원, 삭제 예약은 이것만 한다
            bool _fallbackUsed = false;   // 복사해 둔 사진 한 장을 보내는 중
            try {
                _escCancelRequested = false;
                IsWorkflowRunning = true;
                RefreshTray();
                string cls = WindowClass(fg), title = WindowTitle(fg);
                bool toPhone = IsPhoneLinkWindow(cls, title);
                if (!TryPrepareSend(_rep, _pressAt, !toPhone, ref _scope, ref _fallbackUsed, ref _quietExit)) return;

                _rep.Begin(_scope.Count, toPhone ? Math.Min(_scope.Count, PHONE_LINK_MAX) : _scope.Count);
                // 시작 알림이 뜰 틈을 준다. 알림을 껐으면 짧게
                int settle = !NotificationsEnabled ? 10
                           : _profile == PerfProfile.Turbo ? 20
                           : _profile == PerfProfile.Standard ? 50
                           : 80;
                try { Thread.Sleep(settle); } catch { }
                if (CancelledBeforeExternal(_fallbackUsed, _scope, "start")) return;   // 창과 키를 건드리기 전 마지막 취소 지점

                // 눌린 채인 Ctrl, Shift, Alt를 뗀다
                ReleaseModifiers();
                try { Thread.Sleep(20); } catch { }

                UpdateWfProgress(10);
                UpdateWfProgress(30);
                Log("--- Send Batch Workflow Start ---");
                if (fg == IntPtr.Zero) { _rep.Why = "다른 창으로 바뀌었습니다"; return; }

                string fgProcName = GetWindowProcessName(fg);

                if (IsKakaoWindow(fgProcName, cls)) {
                    Log("Mode: KakaoTalk Batch Send (Proc=" + fgProcName + ", Cls=" + cls + ")");
                    SendKakaoBatch(fg, title, _scope, _fallbackUsed, _rep, workflowSw, ref _sentPaths, ref _wfOk);
                } else if (toPhone) {
                    Log("Mode: Phone Link Batch Send (CF_HDROP Clipboard Paste)");
                    SendPhoneLinkBatch(fg, _scope, _fallbackUsed, _rep, workflowSw, ref _sentPaths, ref _wfOk);
                } else {
                    Log(string.Format("SendBatchWorkflow Rejected: Active window Cls='{0}', Proc='{1}', Title='{2}'", cls, fgProcName, title));
                    _rep.End("대화방이 아닙니다", "카카오톡이나 휴대폰 연결 대화방을 누르고 " + KeyObj(SendKeyName()) + " 누르세요", 2200);
                    PlaySound(false);
                }
            }
            catch (Exception ex) {
                Log("SendBatchWorkflow Error: " + ex.ToString());
                PlaySound(false); _rep.Sounded = true;
                TotalFail++;
            }
            finally {
                FinishSendBatch(_wfOk, _quietExit, _sentPaths, _rep);
            }
        }

        // 보낼 사진을 정하고 저장, 취소, 10장 확인, 복사해 둔 사진까지 살핀다. askMany = 10장 확인을 한다(2장씩 붙이는 휴대폰 연결은 하지 않는다). false = 이미 안내했고 여기서 끝낸다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static bool TryPrepareSend(SendReport _rep, DateTime pressAt, bool askMany, ref System.Collections.Generic.List<string> _scope, ref bool fallbackUsed, ref bool quietExit) {
            // 보낼 사진을 지금 정한다. 이 뒤에 복원하거나 새로 모은 사진은 이번에 보내지도 지우지도 않는다
            System.Collections.Generic.List<string> scope;
            lock (_accumLock) { scope = new System.Collections.Generic.List<string>(_accumulatedImagePaths); _saveFailed.Clear(); }
            _scope = scope;

            WaitForPendingSaves();
            int failedSaves; lock (_accumLock) failedSaves = scope.FindAll(p => _saveFailed.Contains(p)).Count;
            if (failedSaves > 0 && !_escCancelRequested) {   // 저장을 기다리는 사이 실패한 사진이 빠진 채로 보내지 않는다
                Log("SendBatchWorkflow: " + failedSaves + " save(s) failed while waiting — hold, queue preserved.");
                _rep.Fail("사진 " + failedSaves + "장을 저장하지 못했습니다", "나머지는 대기열에 남아 있습니다. 그대로 보내려면 " + KeyObj(SendKeyName()) + " 다시 누르세요.");
                PlaySound(false);
                quietExit = true;
                return false;
            }
            if (_escCancelRequested) {
                Log("SendBatchWorkflow: ESC cancel detected before send — aborting, queue preserved.");
                SendReport.Cancelled();
                PlaySound(false);
                quietExit = true;
                return false;   // 자리는 finally에서 돌려준다
            }

            if (askMany && NeedsSecondPress(scope, pressAt)) { quietExit = true; return false; }
            if (scope.Count > 0) return true;

            // 모아 둔 사진이 없으면 복사해 둔 사진 한 장을 보낸다
            string savedPath = TakeClipboardPhoto();
            if (savedPath == null) { PlaySound(false); quietExit = true; return false; }
            _scope = new System.Collections.Generic.List<string> { savedPath };   // 기다리는 동안 복원된 사진은 이번에 보내지 않는다
            fallbackUsed = true;
            return true;
        }

        // 저장이 덜 끝난 사진을 기다린다. 다 끝나지 않아도 계속하고, 보내기 직전에 ResolveSendScope가 가려낸다
        private static void WaitForPendingSaves() {
            if (Interlocked.CompareExchange(ref _pendingSavesAtomic, 0, 0) <= 0) return;
            int maxWaitMs = _profile == PerfProfile.Turbo ? 800
                          : _profile == PerfProfile.Standard ? 1200
                          : 1500;
            ShowBalloon("사진을 저장하는 중", "끝나면 바로 보냅니다", ToolTipIcon.Info, 1000);
            Stopwatch gateSw = Stopwatch.StartNew();
            while (gateSw.ElapsedMilliseconds < maxWaitMs) {
                if (Interlocked.CompareExchange(ref _pendingSavesAtomic, 0, 0) == 0) break;
                if (_escCancelRequested) break;
                Thread.Sleep(50);
            }
            if (Interlocked.CompareExchange(ref _pendingSavesAtomic, 0, 0) > 0) {
                Log("SendBatchWorkflow: pending saves timeout — proceeding (partial may fail)");
            }
        }

        // 10장 이상은 한 번 더 확인한다. 대화 상자를 쓰면 마우스로 눌러야 하므로 알림과 같은 키로 한다. true = 물어보고 끝낸다
        private static bool NeedsSecondPress(System.Collections.Generic.List<string> scope, DateTime pressAt) {
            int fileCount = scope.Count;
            if (fileCount < CONFIRM_COUNT) return false;
            double sinceConfirm = (pressAt - _lastF4ConfirmAt).TotalMilliseconds;
            string scopeKey = ConfirmKey(scope);   // 확인하는 사이 저장이 끝나 이름만 바뀐 것은 같은 목록으로 본다
            if (sinceConfirm > CONFIRM_MS || scopeKey != _lastF4ConfirmList) {
                _lastF4ConfirmAt = DateTime.Now;
                _lastF4ConfirmList = scopeKey;
                Notices.Post(NoticeKind.Warn, "사진 " + fileCount + "장을 보낼까요?", "1.5초 안에 " + KeyObj(SendKeyName()) + " 한 번 더 누르세요", CONFIRM_MS, true);
                Log(string.Format("SendBatchWorkflow soft-gate armed: {0} items, awaiting confirm F4", fileCount));
                return true;
            }
            _lastF4ConfirmAt = DateTime.MinValue;   // 다음에는 다시 묻는다
            _lastF4ConfirmList = null;
            return false;
        }

        // 복사해 둔 사진 한 장을 대기열에 넣고 그 경로를 돌려준다. null = 보낼 것이 없어 안내했다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static string TakeClipboardPhoto() {
            ClipReadResult result = ClipReadResult.NoImage;
            bool queueFull = false, hasClipImage = false;
            try { hasClipImage = IsClipboardFormatAvailable(CF_BITMAP) || IsClipboardFormatAvailable(CF_DIB); } catch { }
            if (hasClipImage) {
                string fallbackPath = Path.Combine(_pastesTmpDir, string.Format("pastes_fallback_{0}", Guid.NewGuid().ToString("N")));
                string savedPath = ReadClipboardImageToPath(fallbackPath, ShowClipWaitNotice, () => _escCancelRequested, out result);
                DropIfCancelled(ref savedPath, ref result);
                if (savedPath != null) {
                    bool added = false;
                    lock (_accumLock) {
                        if (_escCancelRequested) {   // 잠금을 기다리는 동안의 취소
                            DeleteTempFile(savedPath);
                            result = ClipReadResult.Cancelled;
                        } else if (_accumulatedImagePaths.Count < MAX_QUEUE) {
                            _accumulatedImagePaths.Add(savedPath);
                            added = true;
                            Log("SendBatchWorkflow: Direct clipboard image fallback engaged.");
                        } else {
                            // 기다리는 동안 복원해서 가득 찼다. 모아 둔 사진은 두고 이번 한 장만 버린다
                            Log("SendBatchWorkflow: Fallback discarded — queue cap (" + MAX_QUEUE + ") reached.");
                            DeleteTempFile(savedPath);
                            queueFull = true;
                        }
                    }
                    PersistEmergencyQueue();
                    if (added) return savedPath;
                }
            }
            if (queueFull)
                ShowBalloon("복사한 사진을 보내지 않았습니다", "대기열이 가득 찼습니다(" + MAX_QUEUE + "장). 모아 둔 사진은 그대로입니다.", ToolTipIcon.Warning, 1500);
            else
                ShowClipReadFailure(result, "전송", "보낼 사진이 없습니다", KeyBy(CaptureKeyName()) + " 화면을 캡처하거나 사진을 복사하세요.");
            if (result != ClipReadResult.NoImage) Log("SendBatchWorkflow: clipboard fallback ended (" + result + ").");
            return null;
        }

        // 결과 안내, 정리, 작업 자리 반납. SendBatchWorkflow의 finally에서 한 번 부른다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static void FinishSendBatch(bool _wfOk, bool _quietExit, System.Collections.Generic.List<string> _sentPaths, SendReport _rep) {
            try {
                if (_wfOk) {
                    // 실제로 보낸 사진만 대기열에서 빼고 60초 복원 기록에 남긴다
                    CommitSentScope(_sentPaths ?? new System.Collections.Generic.List<string>(), UNDO_DELETE_MS, "DelayedDeleteThread");
                    PersistEmergencyQueue();
                } else if (!_quietExit) {
                    Log("Batch transfer failed or aborted. Cache preserved.");
                }
                _rep.Finish(_wfOk);

                IsWorkflowRunning = false;
                RefreshTray();
                RefreshDashboard();
            } catch (Exception fx) {
                IsWorkflowRunning = false;
                _rep.Finish(_wfOk);
                Log("SendBatchWorkflow finally error: " + fx.Message);
            } finally {
                Interlocked.Exchange(ref _isProcessing, GATE_FREE);   // 어떤 오류가 나도 한 번만 돌려준다
            }
        }

        private static void SucceedSend(SendReport rep, int count, string where, Stopwatch sw) {
            rep.Sent(count, where);
            PlaySound(true);
            TriggerSuccessFlash();
            TotalSuccess++;
            TotalTimeMs += sw.ElapsedMilliseconds;
        }

        // 통계에 실패로 남는 것만. 취소나 저장 중은 rep을 바로 부른다
        private static void FailSend(SendReport rep, string why, string next = null) {
            rep.Fail(why, next);
            PlaySound(false);
            TotalFail++;
        }

        // F4 때 정한 사진을 실제 파일로 바꾼다. pending = 저장 중이거나 저장에 실패한 수(하나라도 있으면 보내지 않는다), missing = 지워졌거나 파일이 없는 수(빼고 보낸다)
        private static System.Collections.Generic.List<string> ResolveSendScope(System.Collections.Generic.List<string> scope, out int missing, out int pending) {
            System.Collections.Generic.List<string> sent = new System.Collections.Generic.List<string>();
            missing = 0; pending = 0;
            lock (_accumLock) {
                foreach (string p in scope) {
                    string hit = null;
                    foreach (string cand in PhotoPathCandidates(p))
                        if (_accumulatedImagePaths.Contains(cand) && File.Exists(cand)) { hit = cand; break; }
                    if (hit != null) sent.Add(hit);
                    else if (_saveFailed.Contains(p) || (IsSavingPath(p) && _accumulatedImagePaths.Contains(p))) pending++;
                    else missing++;
                }
            }
            return sent;
        }

        // 10장 확인에서 같은 목록인지 비교하는 글
        private static string ConfirmKey(System.Collections.Generic.List<string> scope) {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (string p in scope) {
                string name = Path.GetFileName(p);
                string k = _appTmpName.IsMatch(name) ? Path.Combine(Path.GetDirectoryName(p), Path.GetFileNameWithoutExtension(p)) : p;
                sb.Append(k.ToLowerInvariant()).Append('|');
            }
            return sb.ToString();
        }

        // 키 입력이나 클립보드를 건드리기 직전의 취소 지점. 복사해 둔 사진을 보내려던 것이면 그 임시 한 장만 지운다
        private static bool CancelledBeforeExternal(bool fallbackUsed, System.Collections.Generic.List<string> scope, string stage) {
            if (!_escCancelRequested) return false;
            if (fallbackUsed && scope != null && scope.Count == 1) {
                string fb = scope[0];
                lock (_accumLock) _accumulatedImagePaths.Remove(fb);
                DeleteTempFile(fb);
                PersistEmergencyQueue();
            }
            Log("SendBatchWorkflow: ESC before external action (" + stage + ") — cancelled, nothing sent.");
            return true;   // 안내와 소리는 SendReport.Finish가 한 번 낸다
        }

        // 전송 한 번의 결과 안내. 시작을 알렸으면 어떤 이유로 끝나도 결과가 정확히 한 번 나온다.
        internal sealed class SendReport {
            public static volatile bool Active;   // 보내는 중(알림을 꺼도 같음). 이 동안에는 대시보드를 열지 않는다
            private bool _started, _reported;
            private int _count;
            public bool Committed;    // 파일 창 확인이나 붙여넣기를 이미 했는가. 그 뒤의 오류는 갔는지 알 수 없다
            public bool Sounded;
            public string Why;        // 따로 알리지 않고 끝날 때의 이유
            public string CloseHint;  // 다음 행동 앞에 붙일 말
            public void Begin(int count, int now = 0) { _started = true; _count = count; Active = true; Notices.Post(NoticeKind.Sending, (now > 0 ? now : count) + "장 보내는 중", "대화방을 그대로 두세요", 0); }
            public void Sent(int count, string where) { if (_reported) return; _reported = true; Notices.Post(NoticeKind.Sent, count + "장 보냈습니다", where, 2000); }
            // 휴대폰 연결: 입력 칸에 붙이기만 했다. 보내기는 사용자가 누른다
            public void Attached(int count, int left) {
                if (_reported) return;
                _reported = true;
                if (left > 0) Notices.Post(NoticeKind.Sent, count + "장 붙였습니다. " + left + "장 남음", "붙은 사진을 보낸 뒤 " + KeyObj(SendKeyName()) + " 다시 누르세요", 4000);
                else Notices.Post(NoticeKind.Sent, count + "장 붙였습니다", "휴대폰 연결", 2000);
            }
            // 실패가 아닌 짧은 안내로 끝낸다
            public void End(string title, string text, int ms) { _reported = true; Notices.Post(NoticeKind.Warn, title, text, ms, true, true); }
            public void StillSaving(int count) { End("사진 " + count + "장을 아직 저장하는 중입니다", "잠시 뒤 " + KeyObj(SendKeyName()) + " 다시 누르세요", 1800); }
            public void NoFiles() { Fail("사진 파일을 찾지 못했습니다", "대기열을 열어 '파일 없음' 사진을 지우고 다시 모으세요."); }
            private static bool HasPhotos() { lock (_accumLock) return _accumulatedImagePaths.Count > 0; }
            public static void Cancelled() { Notices.Post(NoticeKind.Info, "전송을 취소했습니다", HasPhotos() ? "사진은 대기열에 남아 있습니다" : "", 1500, true, true); }
            public void Fail(string why, string next = null) {
                if (_reported) return;
                _reported = true;
                if (!Committed && _escCancelRequested) { Cancelled(); return; }
                Notices.Post(NoticeKind.Bad, Committed ? "전송됐는지 확인해 주세요" : "사진을 보내지 못했습니다",
                    why + ". " + (next ?? "사진 " + _count + "장은 대기열에 남아 있습니다. " + (Committed ? "이미 갔으면 지우고, 안 갔으면 다시 보내세요."
                        : CloseHint + "대화방을 누르고 " + KeyObj(SendKeyName()) + " 다시 누르세요.")), 0, true, true);
            }
            public void Finish(bool ok) {
                if (_started && !ok && !_reported) { Fail(Why ?? "보내는 중에 오류가 났습니다"); if (!Sounded) PlaySound(false); }
                if (_started) Active = false;
            }
        }

        #endregion

        #region 12 카카오톡 전송
        // 역할: 카카오톡 창을 알아보고, Ctrl+T로 파일 창을 열어 경로를 넣고 확인한다.
        // 시작점: SendKakaoBatch, IsKakaoWindow(창 판정), AdaptiveSmartPulse(파일 창 열기), SecondDialogOk
        // 주의: 카카오톡의 파일 창 구조가 바뀌면 PollUntilDialog와 FindEditInDialog를 먼저 본다.
        // 전송할 프로그램을 추가할 때: 이 뒤에 새 구획을 만들고 04 TryHandleSendKey, 11 SendBatchWorkflow, 18 트레이 표시, 19 Dash(여는 조건), 03 설정 창 설명, 22 설명서를 고친다

        // 카카오톡 창인가. 훅과 전송이 함께 쓴다. 둘의 판정이 다르면 키만 삼키고 보내지 않는 일이 생긴다
        internal static bool IsKakaoWindow(string procName, string cls) {
            if (!string.IsNullOrEmpty(procName)) {
                for (int i = 0; i < KakaoProcNames.Length; i++) {
                    if (string.Equals(procName, KakaoProcNames[i], StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            // 프로세스 이름을 읽지 못하면 예전 카카오톡의 창 종류로 본다
            return cls == "EVA_Window_Dblclk" || cls == "EVA_Window";
        }

        // 카카오톡: Ctrl+T로 파일 창을 열고 경로를 넣어 확인한 뒤, 확인 창에서 Enter를 누른다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static void SendKakaoBatch(IntPtr fg, string title, System.Collections.Generic.List<string> _scope, bool _fallbackUsed, SendReport _rep, Stopwatch workflowSw, ref System.Collections.Generic.List<string> _sentPaths, ref bool _wfOk) {
            uint pid; GetWindowThreadProcessId(fg, out pid);
            
            ProcBits bits = GetProcessBits(pid);
            
            // 64비트로 확인된 카카오톡에서만 빠른 등급을 쓴다. 알 수 없으면 가장 느린 등급
            PerfProfile activeProfile = (bits == ProcBits.Native64) ? _profile : PerfProfile.Conservative;
            
            Log(string.Format("SendBatchWorkflow KakaoTalk Resolution: bits={0} → ActiveProfile={1}", bits, activeProfile));
            
            int focusSettleMs = (activeProfile == PerfProfile.Turbo) ? 30 : (activeProfile == PerfProfile.Standard) ? 50 : 80;
            int setTextSettleMs = (activeProfile == PerfProfile.Turbo) ? 30 : (activeProfile == PerfProfile.Standard) ? 50 : 80;
            int spaceSettleMs = (activeProfile == PerfProfile.Turbo) ? 10 : (activeProfile == PerfProfile.Standard) ? 20 : 30;

            IntPtr hDlg = AdaptiveSmartPulse(pid, fg, activeProfile);
            if (hDlg == IntPtr.Zero) _rep.Why = _pulseLostFocus ? "다른 창으로 바뀌었습니다" : "카카오톡 파일 창이 열리지 않았습니다";
            if (hDlg == IntPtr.Zero && !_pulseLostFocus) foreach (IntPtr h in DialogsOf(pid)) if (IsWindowVisible(h)) _rep.CloseHint = "열려 있는 파일 창을 닫고 ";
            if (hDlg == IntPtr.Zero) return;

            IntPtr hEdit = IntPtr.Zero;
            for (int attempt = 0; attempt < 10; attempt++) {
                hEdit = FindEditInDialog(hDlg);
                if (hEdit != IntPtr.Zero) break;
                Thread.Sleep(30);
            }
            
            if (hEdit == IntPtr.Zero) { _rep.Why = "파일 창에 사진을 넣지 못했습니다"; _rep.CloseHint = "열려 있는 파일 창을 닫고 "; return; }

            StringBuilder sbPaths = new StringBuilder();
            int missing, pendingInScope;
            _sentPaths = ResolveSendScope(_scope, out missing, out pendingInScope);
            int included = _sentPaths.Count;
            for (int si = 0; si < _sentPaths.Count; si++) {
                if (si > 0) sbPaths.Append(" ");
                sbPaths.Append("\"").Append(_sentPaths[si]).Append("\"");
            }
            // 일부만 보내지 않도록 저장 중인 사진이 있으면 모두 미룬다. ResolveSendScope가 한 잠금 안에서 판정한 값만 쓴다
            if (pendingInScope > 0) {
                Log("A1/C2 KakaoTalk: saves pending in scope — hold, full queue preserved.");
                _rep.StillSaving(pendingInScope);
                PlaySound(false);
                return;
            }
            if (included == 0) {
                Log("A1 KakaoTalk: No files exist on disk — abort, queue preserved.");
                _rep.NoFiles();
                PlaySound(false);
                return;
            }
            if (missing > 0) Log(string.Format("A1 KakaoTalk: {0} permanently-missing files skipped (external delete).", missing));
            string combinedPaths = sbPaths.ToString();
            
            UpdateWfProgress(60);
            try { Thread.Sleep(150); } catch { }   // 파일 창이 자리를 잡을 때까지
            if (!TryInjectPaths(hEdit, hDlg, pid, combinedPaths, _sentPaths, focusSettleMs, setTextSettleMs, spaceSettleMs)) {
                Log("KakaoTalk: path injection verify FAILED after retries — abort, queue preserved.");
                FailSend(_rep, "파일 창에 사진을 넣지 못했습니다");
                IntPtr _rc; Ask(hDlg, WM_COMMAND, (IntPtr)IDCANCEL, IntPtr.Zero, out _rc, 2000);   // 파일 창을 닫는다
                return;
            }

            if (CancelledBeforeExternal(_fallbackUsed, _scope, "kakao-ok")) { IntPtr _rc; Ask(hDlg, WM_COMMAND, (IntPtr)IDCANCEL, IntPtr.Zero, out _rc, 2000); return; }   // 여기까지는 Esc로 깨끗이 취소된다
            _rep.Committed = true;
            IntPtr _ro; bool okAnswered = SendMessageTimeout(hDlg, WM_COMMAND, (IntPtr)IDOK, IntPtr.Zero, 0, 15000, out _ro) != IntPtr.Zero;   // 느린 처리를 멈춤으로 보지 않는다
            if (!okAnswered) Log("KakaoTalk: file dialog did not answer OK in time.");
            UpdateWfProgress(80);
            bool dialogClosed = PollUntil(() => !IsWindow(hDlg), okAnswered ? 700 : 1500, 20);
            if (!dialogClosed && okAnswered) dialogClosed = SecondDialogOk(hDlg, hEdit, pid, _sentPaths);
            Log("KakaoTalk: File dialog closed=" + dialogClosed);

            IntPtr hConfirm = IntPtr.Zero;
            bool focusLost = false;
            bool confirmFound = dialogClosed && PollUntil(() => {   // 파일 창이 그대로면 Enter를 보내지 않고 미확인으로 끝낸다
                IntPtr fgConfirm = GetForegroundWindow();
                if (fgConfirm != IntPtr.Zero && fgConfirm != fg) {
                    uint fgPid; GetWindowThreadProcessId(fgConfirm, out fgPid);
                    if (fgPid == pid) {
                        hConfirm = fgConfirm;
                        return true;
                    } else {
                        // 앞 창이 다른 프로그램으로 바뀌었으면 기다리지 않는다
                        focusLost = true;
                        return true;
                    }
                }
                return false;
            }, 1000, 20);
            
            if (focusLost) {
                string stolenApp = GetForegroundProcessName();
                Log("KakaoTalk: Early exit polling - focus lost to: " + stolenApp);
            } else if (dialogClosed && !confirmFound) {
                Log("KakaoTalk: Confirm dialog not detected (focus loss or slow response) — relying on S2 guard.");
            }
            
            Thread.Sleep(50);
            
            // Enter를 누르기 직전에 앞 창을 다시 본다
            bool returnSent = false, returnTried = false;
            uint nowPid = 0; if (hConfirm != IntPtr.Zero) GetWindowThreadProcessId(GetForegroundWindow(), out nowPid);
            if (dialogClosed && !focusLost && !_escCancelRequested && (hConfirm != IntPtr.Zero ? nowPid == pid : VerifyTargetActive(fg, pid))) {   // 확인 창을 찾은 뒤에 다른 프로그램이 앞으로 나왔으면 누르지 않는다. Esc로 파일 창이 닫힌 것이면 대화방에 Enter가 들어간다
                returnTried = true;
                returnSent = PhysicalKey(VK_RETURN);   // 누름과 뗌이 모두 들어가야 보낸 것으로 본다
                if (!returnSent) Log("KakaoTalk: Return key not fully accepted — treated as unconfirmed.");
            } else {
                Log("KakaoTalk: Skipped Return key — dialog still open or foreground is not KakaoTalk.");
            }

            if (!dialogClosed) {
                // 파일 창이 닫히지 않았으면 보내지 않은 것이다
                Log("KakaoTalk Batch Send: Dialog did not close — queue preserved for safety.");
                FailSend(_rep, "파일 창이 닫히지 않았습니다");
            } else if (returnTried && !returnSent) {   // 다시 누르지 않는다. 이미 들어갔으면 두 번 보내게 된다
                Log("KakaoTalk Batch Send: Return not fully accepted — unconfirmed. Queue preserved.");
                FailSend(_rep, "전송 키가 끝까지 입력되지 않았습니다");
            } else if (focusLost || !returnSent) {   // Enter를 누르지 않았으면 갔는지 알 수 없으므로 사진을 남긴다
                Log("KakaoTalk Batch Send: Foreground stolen before confirm — Return skipped, unconfirmed. Queue preserved.");
                FailSend(_rep, _escCancelRequested ? "보내는 중에 Esc를 눌렀습니다. 카카오톡에 확인 창이 떠 있으면 먼저 닫으세요" : "보내는 중에 다른 창으로 바뀌었습니다");
            } else {
                UpdateWfProgress(100);
                _wfOk = true;
                Log("KakaoTalk Batch Send SUCCESS.");
                SucceedSend(_rep, _sentPaths.Count, title, workflowSw);
            }
        }

        // 경로가 정말 들어갔는지 읽어서 확인하고, 아니면 최대 다섯 번 다시 넣는다. 확인하지 않고 [열기]를 누르면 빈 파일 창이 남고 전송이 실패했다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static bool TryInjectPaths(IntPtr hEdit, IntPtr hDlg, uint pid, string combinedPaths, System.Collections.Generic.List<string> paths, int focusSettleMs, int setTextSettleMs, int spaceSettleMs) {
            for (int r = 0; r < 5; r++) {
                if (!IsWindow(hEdit)) break;
                IntPtr _r;
                if (!Ask(hEdit, WM_SETFOCUS, IntPtr.Zero, IntPtr.Zero, out _r)) { Log("KakaoTalk: file dialog not responding."); break; }
                Thread.Sleep(focusSettleMs);
                if (SendMessageTimeout(hEdit, WM_SETTEXT, IntPtr.Zero, combinedPaths, 2, 5000, out _r) == IntPtr.Zero) { Log("KakaoTalk: file dialog not responding."); break; }
                Thread.Sleep(setTextSettleMs);
                if (VerifyTargetActive(hDlg, pid)) { PhysicalKey(VK_SPACE); Thread.Sleep(spaceSettleMs); PhysicalKey(VK_BACK); }   // 다른 프로그램이 앞이면 그 창에 입력된다
                Stopwatch _vsw = Stopwatch.StartNew(); bool verified = false;
                while (_vsw.ElapsedMilliseconds < 800) {
                    int _len = Ask(hEdit, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, out _r) ? (int)_r : 0;
                    if (_len > 0) {
                        StringBuilder _sbGet = new StringBuilder(_len + 2);
                        SendMessageTimeout(hEdit, WM_GETTEXT, (IntPtr)_sbGet.Capacity, _sbGet, 2, 5000, out _r);
                        string _cur = _sbGet.ToString();
                        bool _ok = InjectedPathsInOrder(_cur, paths);
                        if (_ok) { verified = true; break; }
                    }
                    Thread.Sleep(10);
                }
                if (verified) { Log(string.Format("KakaoTalk: path inject verified at attempt {0}", r + 1)); return true; }
                Log(string.Format("KakaoTalk: path inject attempt {0} not verified, retrying...", r + 1));
                Thread.Sleep(40);
            }
            return false;
        }

        static class Timing {
            public static int[] HoldTimes(PerfProfile p) {
                switch(p) {
                    case PerfProfile.Turbo:        return new[]{30, 80, 150};
                    case PerfProfile.Standard:     return new[]{80, 200, 500};
                    case PerfProfile.Conservative: return new[]{200, 500, 1000};
                    default: return new[]{80, 200, 500};
                }
            }
            public static int[] ScanTimes(PerfProfile p) {
                switch(p) {
                    case PerfProfile.Turbo:        return new[]{300, 600, 1200};
                    case PerfProfile.Standard:     return new[]{800, 1500, 3000};
                    case PerfProfile.Conservative: return new[]{1500, 3000, 5000};
                    default: return new[]{800, 1500, 3000};
                }
            }
            public static int PollInterval(PerfProfile p) {
                switch(p) { case PerfProfile.Turbo:return 15; case PerfProfile.Standard:return 15; default:return 30; }
            }
        }

        // 카카오톡에 Ctrl+T를 보내 파일 창을 연다. 키를 보낸 뒤 기다리는 시간을 늘려 가며 다시 하고, 세 번 이어 성공했으면 마지막에 통한 단계부터 시작한다
        private static IntPtr AdaptiveSmartPulse(uint targetPid, IntPtr activeWnd, PerfProfile activeProfile) {
            _pulseLostFocus = false;
            int[] holds = Timing.HoldTimes(activeProfile);
            int[] scans = Timing.ScanTimes(activeProfile);
            int interval = Timing.PollInterval(activeProfile);
            int startIdx = (_successStreak >= 3) ? _lastSuccessStep : 0;
            System.Collections.Generic.List<IntPtr> before = new System.Collections.Generic.List<IntPtr>();   // Ctrl+T 전부터 있던 파일 창
            foreach (IntPtr h in DialogsOf(targetPid)) if (IsWindowVisible(h)) before.Add(h);

            for (int attempt = startIdx; attempt < holds.Length; attempt++) {
                if (!ActivateAndWait(activeWnd, 1000)) {
                    if (!VerifyTargetActive(activeWnd, targetPid)) {
                        string stolenApp = GetForegroundProcessName();
                        Log("A5: Target window no longer foreground — fast abort. Foreground=" + stolenApp);
                        _pulseLostFocus = true;
                        return IntPtr.Zero;
                    }
                    Log(string.Format("SmartPulse attempt {0}: Focus failed, retrying", attempt));
                    continue;
                }
                Thread.Sleep(interval);
                
                ComboKey(VK_LCONTROL, VK_T);
                Thread.Sleep(holds[attempt]);

                IntPtr hDlg = PollUntilDialog(targetPid, activeWnd, before, scans[attempt], interval);
                if (hDlg != IntPtr.Zero) {
                    _lastSuccessStep = attempt;
                    _successStreak++;
                    IntPtr owner = GetWindow(hDlg, GW_OWNER);
                    Log(string.Format("Dialog found: hold={0}ms, streak={1}, owner={2}{3}", holds[attempt], _successStreak, owner == activeWnd ? "target" : ClassOf(owner), before.Contains(hDlg) ? ", left from before" : ""));
                    return hDlg;
                }
            }
            _successStreak = 0;
            _lastSuccessStep = 0;
            return IntPtr.Zero;
        }

        private static System.Collections.Generic.IEnumerable<IntPtr> DialogsOf(uint pid) {
            IntPtr h = IntPtr.Zero;
            while ((h = FindWindowEx(IntPtr.Zero, h, "#32770", null)) != IntPtr.Zero) { uint dp; GetWindowThreadProcessId(h, out dp); if (dp == pid) yield return h; }
        }

        // 전송에 실패해 다른 대화방에 열린 채 남은 파일 창을 쓰면 사진이 그 방으로 간다. 전부터 있던 창은 주인이 다른 대화방이면 건너뛴다
        private static IntPtr PollUntilDialog(uint pid, IntPtr target, System.Collections.Generic.List<IntPtr> before, int timeoutMs, int intervalMs) {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs) {
                foreach (IntPtr h in DialogsOf(pid)) {
                    IntPtr owner = h != target && before.Contains(h) ? GetWindow(h, GW_OWNER) : IntPtr.Zero;   // 남은 파일 창이 앞에 있는 채로 누른 F4는 그 창으로 보낸다
                    if (owner != IntPtr.Zero && owner != target && IsWindowVisible(owner)) continue;
                    Thread.Sleep(20); return h;
                }
                Thread.Sleep(intervalMs);
            }
            return IntPtr.Zero;
        }

        private static IntPtr FindEditInDialog(IntPtr hDlg) {
            IntPtr hComboEx = FindWindowEx(hDlg, IntPtr.Zero, "ComboBoxEx32", null);
            if (hComboEx != IntPtr.Zero) {
                IntPtr hCombo = FindWindowEx(hComboEx, IntPtr.Zero, "ComboBox", null);
                IntPtr hE = IntPtr.Zero;
                if (hCombo != IntPtr.Zero) hE = FindWindowEx(hCombo, IntPtr.Zero, "Edit", null);
                if (hE == IntPtr.Zero) hE = FindWindowEx(hComboEx, IntPtr.Zero, "Edit", null);
                if (hE != IntPtr.Zero) return hE;
            }
            return FindEditRecursive(hDlg, 20);
        }

        private static IntPtr FindEditRecursive(IntPtr p, int maxDepth) {
            if (maxDepth <= 0) return IntPtr.Zero;
            IntPtr f = FindWindowEx(p, IntPtr.Zero, "Edit", null); if (f != IntPtr.Zero) return f;
            IntPtr c = FindWindowEx(p, IntPtr.Zero, null, null);
            while (c != IntPtr.Zero) { f = FindEditRecursive(c, maxDepth - 1); if (f != IntPtr.Zero) return f; c = FindWindowEx(p, c, null, null); }
            return IntPtr.Zero;
        }

        // 입력칸에서 읽은 글이 넣으려던 경로와 개수, 순서, 값까지 똑같은가. 일부가 잘리거나 겹치거나 뒤에 다른 글자가 붙었으면 false
        private static bool InjectedPathsInOrder(string cur, System.Collections.Generic.List<string> paths) {
            if (string.IsNullOrEmpty(cur) || paths == null || paths.Count == 0) return false;
            System.Collections.Generic.List<string> got = new System.Collections.Generic.List<string>();
            int i = 0;
            while (i < cur.Length) {
                if (char.IsWhiteSpace(cur[i])) { i++; continue; }
                if (cur[i] != '"') return false;
                int end = cur.IndexOf('"', i + 1);
                if (end < 0) return false;
                got.Add(cur.Substring(i + 1, end - i - 1));
                i = end + 1;
                if (i < cur.Length && !char.IsWhiteSpace(cur[i])) return false;   // 닫는 따옴표 뒤에는 빈칸만 올 수 있다
            }
            return SameList(got, paths);
        }

        // [열기] 신호에 답하고도 파일 창이 그대로 열려 있을 때만 한 번 더 보낸다. 돌려주는 값은 창이 닫혔는지다.
        //   실제 Windows 파일 창으로 시험한 결과(2026-12-22): 첫 신호가 받아들여지면 답하는 순간 창이 숨는다. 두 번 보내도 고른 파일은 한 번만 돌아온다.
        //   근거: 2026-07~12 로그에서 4,494번 중 40번이 이 상태로 실패했고, 성공한 전송은 모두 0.53초 안에 닫혔다.
        private static bool SecondDialogOk(IntPtr hDlg, IntPtr hEdit, uint pid, System.Collections.Generic.List<string> paths) {
            IntPtr r; string text = "";
            if (Ask(hEdit, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, out r, 500) && (int)r > 0) {
                StringBuilder sb = new StringBuilder((int)r + 2);
                SendMessageTimeout(hEdit, WM_GETTEXT, (IntPtr)sb.Capacity, sb, 2, 500, out r);
                text = sb.ToString();
            }
            string state = DialogState(hDlg, pid) + " textLen=" + text.Length;
            IntPtr okBtn = GetDlgItem(hDlg, IDOK);
            if (!IsWindow(hDlg)) return true;
            string no = _escCancelRequested ? "esc" : !IsWindowVisible(hDlg) ? "hidden" : !IsWindowEnabled(hDlg) || (okBtn != IntPtr.Zero && !IsWindowEnabled(okBtn)) ? "disabled"
                      : !VerifyTargetActive(hDlg, pid) ? "other app in front" : !InjectedPathsInOrder(text, paths) ? "text changed" : null;
            bool answered = no == null && SendMessageTimeout(hDlg, WM_COMMAND, (IntPtr)IDOK, IntPtr.Zero, 0, 5000, out r) != IntPtr.Zero;   // 판정과 신호 사이에 파일 쓰기(Log)를 두지 않는다
            Log("KakaoTalk: file dialog still open after OK, " + (no == null ? "sent OK once more" : "no retry: " + no) + ". " + state);
            bool closed = PollUntil(() => !IsWindow(hDlg), 800, 20);
            if (no == null) Log("KakaoTalk: second OK closed=" + closed + " answered=" + answered);
            return closed;
        }

        // 파일 창이 왜 안 닫히는지 알아내기 위한 기록. 창 제목과 경로는 적지 않는다
        private static string DialogState(IntPtr hDlg, uint pid) {
            GUITHREADINFO gui = new GUITHREADINFO(); gui.cbSize = Marshal.SizeOf(gui); GetGUIThreadInfo(0, ref gui);
            StringBuilder list = new StringBuilder();
            IntPtr h = IntPtr.Zero;
            for (int n = 0; n < 2000 && (h = FindWindowEx(IntPtr.Zero, h, null, null)) != IntPtr.Zero; n++) {
                uint p; GetWindowThreadProcessId(h, out p);
                if (p == pid && IsWindowVisible(h)) list.Append(list.Length > 0 ? "," : "").Append(ClassOf(h));
            }
            return "front=" + ClassOf(GetForegroundWindow()) + " focus=" + ClassOf(gui.hwndFocus) + " enabled=" + IsWindowEnabled(hDlg) + " windows=" + list;
        }

        private static ProcBits GetProcessBits(uint pid) {
            IntPtr hProcess = IntPtr.Zero;
            try {
                hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProcess != IntPtr.Zero) {
                    bool wow;
                    if (IsWow64Process(hProcess, out wow)) {
                        return wow ? ProcBits.Wow64 : ProcBits.Native64;
                    }
                }
            } catch { }
            finally {
                if (hProcess != IntPtr.Zero) CloseHandle(hProcess);
            }
            return ProcBits.Unknown;
        }

        #endregion

        #region 13 휴대폰 연결 전송
        // 역할: 휴대폰 연결 창을 알아보고, 사진 목록을 클립보드에 넣어 붙여넣는다.
        // 시작점: SendPhoneLinkBatch, IsPhoneLinkWindow(창 판정)
        // 주의: 붙여넣기 직전에 클립보드가 바뀌어 넣어 둔 사진 목록이 아니면 보내지 않는다.

        private const int PHONE_LINK_MAX = 2;   // 휴대폰 연결은 사진을 한 번에 2장까지만 받고, 넘친 것은 알리지 않고 버린다

        // 휴대폰 연결: 앞의 2장만 클립보드에 넣고 Ctrl+V. 나머지는 대기열에 남아 다음 F4에 이어 간다. 받았는지는 알 수 없어 앞 창이 그대로였는지만 본다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static void SendPhoneLinkBatch(IntPtr fg, System.Collections.Generic.List<string> _scope, bool _fallbackUsed, SendReport _rep, Stopwatch workflowSw, ref System.Collections.Generic.List<string> _sentPaths, ref bool _wfOk) {
            PerfProfile activeProfile = _profile;
            int phoneLinkClipSettleMs = (activeProfile == PerfProfile.Turbo) ? 100 : (activeProfile == PerfProfile.Standard) ? 150 : 200;
            int phoneLinkSettleMs = (activeProfile == PerfProfile.Turbo) ? 700 : (activeProfile == PerfProfile.Standard) ? 1000 : 1500;
            
            int missingCount, pendingInScope;
            _sentPaths = ResolveSendScope(_scope, out missingCount, out pendingInScope);
            int includedCount = _sentPaths.Count;
            if (pendingInScope > 0) {
                Log("A1/C2 PhoneLink: saves pending in scope — hold, full queue preserved.");
                _rep.StillSaving(pendingInScope);
                PlaySound(false);
                return;
            }
            if (includedCount == 0) {
                Log("A1 PhoneLink: All queued files missing on disk — abort, queue preserved.");
                _rep.NoFiles();
                PlaySound(false);
                return;
            }
            if (missingCount > 0) Log(string.Format("A1/C2 PhoneLink: {0} permanently-missing files skipped (external delete).", missingCount));
            int left = Math.Max(0, includedCount - PHONE_LINK_MAX);
            if (left > 0) _sentPaths.RemoveRange(PHONE_LINK_MAX, left);

            // 클립보드를 백업하거나 되돌리지 않는다. Win+Shift+S 직후 클립보드를 읽다가 메모리 접근 오류(0xC0000005)로 프로그램이 꺼진 일이 있었다.
            if (CancelledBeforeExternal(_fallbackUsed, _scope, "phonelink-clipboard")) return;
            uint targetPid; GetWindowThreadProcessId(fg, out targetPid);
            if (!VerifyTargetActive(fg, targetPid)) {   // 기다리는 동안 다른 프로그램으로 옮겨 갔으면 그곳에서 복사한 내용을 덮지 않는다
                Log("Phone Link Batch Send: foreground changed before clipboard write — aborted.");
                _rep.Why = "다른 창으로 바뀌었습니다"; TotalFail++; return;
            }
            if (SetClipboardHDropFormat(_sentPaths)) {
                uint clipSeq = GetClipboardSequenceNumber();
                UpdateWfProgress(60);
                Thread.Sleep(phoneLinkClipSettleMs);
                
                // Ctrl+V 직전에 앞 창을 다시 본다
                if (!VerifyTargetActive(fg, targetPid)) {
                    Log("Phone Link Batch Send: Foreground changed before Ctrl+V — aborting safely.");
                    FailSend(_rep, "다른 창으로 바뀌었습니다");
                    return;
                }
                
                if (GetClipboardSequenceNumber() != clipSeq && !ClipboardStillHas(_sentPaths)) {   // 바뀐 때에만 내용을 읽는다
                    Log("Phone Link Batch Send: clipboard replaced before Ctrl+V — aborting safely.");
                    FailSend(_rep, "다른 프로그램이 클립보드를 바꿨습니다");
                    return;
                }

                _rep.Committed = true;
                bool pasteSent = ComboKey(VK_LCONTROL, 0x56);   // Ctrl+V. 이벤트 네 개가 모두 들어가야 한다
                UpdateWfProgress(80);
                Thread.Sleep(phoneLinkSettleMs);   // 휴대폰 연결이 사진을 받을 때까지
                
                UpdateWfProgress(100);
                // 휴대폰 연결이 받았는지는 알 수 없다. 화면 요소를 읽으면(UIA) 휴대폰 연결이 잠기므로 쓰지 않는다. 붙여넣는 동안 앞 창이 그대로였는지만 본다.
                // 입력 칸 밖에 붙여넣은 경우는 가려내지 못한다. 그때는 묶음 복원으로 되살린다.
                if (pasteSent && VerifyTargetActive(fg, targetPid)) {
                    _wfOk = true;
                    Log("Phone Link Batch Send: foreground retained — auto-clearing (recall via Ctrl+Z).");
                    _rep.Attached(_sentPaths.Count, left);   // 여기서 알렸으므로 SucceedSend는 소리와 통계만 맡는다
                    SucceedSend(_rep, _sentPaths.Count, "휴대폰 연결", workflowSw);
                } else if (!pasteSent) {   // 다시 누르라고 권하지 않는다. 일부가 들어갔으면 두 번 붙을 수 있다
                    Log("Phone Link Batch Send: Ctrl+V not fully accepted — queue preserved.");
                    FailSend(_rep, "전송 키가 끝까지 입력되지 않았습니다");
                } else {
                    Log("Phone Link Batch Send: foreground lost during/after paste — queue preserved.");
                    FailSend(_rep, "보내는 중에 다른 창으로 바뀌었습니다");
                }
            } else {
                // 사진 목록을 클립보드에 모두 넣지 못했다. 일부만 붙여넣지 않는다
                Log("Phone Link Batch Send: file list incomplete or clipboard write failed — aborted before paste, queue preserved.");
                if (_sentPaths.TrueForAll(File.Exists)) FailSend(_rep, "다른 프로그램이 클립보드를 쓰고 있습니다");
                else FailSend(_rep, "사진 파일을 찾지 못했습니다", "대기열을 열어 '파일 없음' 사진을 지우고 다시 보내세요.");
            }
        }

        // 휴대폰 연결 창인가. 훅과 전송이 함께 쓴다
        internal static bool IsPhoneLinkWindow(string cls, string title) {
            return (cls == "ApplicationFrameWindow" || cls == "WinUIDesktopWin32WindowClass") &&
                   (title.Contains("Phone Link") || title.Contains("휴대폰"));
        }

        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static bool SetClipboardHDropFormat(System.Collections.Generic.List<string> paths) {
            try {
                System.Collections.Specialized.StringCollection sc = new System.Collections.Specialized.StringCollection();
                foreach (string path in paths) {
                    if (File.Exists(path)) sc.Add(path);
                }
                // 사진이 하나라도 빠지면 클립보드를 건드리기 전에 멈춘다. 일부만 붙이고 모두 보낸 것으로 처리하지 않게
                if (sc.Count != paths.Count) { Log("SetClipboardHDropFormat: " + (paths.Count - sc.Count) + " file(s) missing — not set."); return false; }
                if (sc.Count == 0) return false;
                GuardExternal("SetClipboardData(HDROP)");
                // 캡처 직후에는 다른 프로그램이 클립보드를 쥐고 있을 수 있어 먼저 열고 비운다
                try { if (OpenClipboard(IntPtr.Zero)) { EmptyClipboard(); CloseClipboard(); } } catch { }
                Clipboard.SetFileDropList(sc);
                return true;
            } catch (Exception ex) {
                if (ex is AccessViolationException) Log("SetClipboardHDropFormat: AV absorbed — failed to set file drop list.");
                else Log("SetClipboardHDropFormat Error: " + ex.Message);
                return false;
            }
        }

        // 클립보드가 바뀐 흔적이 있을 때만 부른다. 내용을 확인하지 못하면 붙여넣지 않는다
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private static bool ClipboardStillHas(System.Collections.Generic.List<string> paths) {
            try {
                if (!IsClipboardFormatAvailable(CF_HDROP)) return false;
                System.Collections.Specialized.StringCollection c = Clipboard.GetFileDropList();
                if (c.Count != paths.Count) return false;
                for (int i = 0; i < c.Count; i++) if (!string.Equals(c[i], paths[i], StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            } catch (Exception ex) { Log("ClipboardStillHas: " + ex.Message); return false; }
        }

        #endregion

        #region 14 창 확인과 키 입력
        // 역할: 앞 창 확인, 창 활성화, 키 보내기.
        // 주의: 키를 보내는 함수는 앞 창을 확인하지 않는다. 부르기 전에 VerifyTargetActive로 확인한다. 상대 창에 묻는 일은 Ask로 해서 끝없이 기다리지 않는다.

        // 창을 앞으로 부르고 실제로 앞에 올 때까지 기다린다
        private static bool ActivateAndWait(IntPtr hwnd, int timeoutMs = 2000) {
            if (hwnd == IntPtr.Zero) return false;

            if (IsIconic(hwnd)) { ShowWindow(hwnd, 9); Thread.Sleep(200); }

            IntPtr fgHwnd = GetForegroundWindow();
            uint dp;
            uint fgT = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, out dp) : 0;
            uint myT = GetCurrentThreadId();
            uint tgT = GetWindowThreadProcessId(hwnd, out dp);

            bool aFg = false, aTg = false;
            try {
                if (fgT != 0 && fgT != myT) aFg = AttachThreadInput(myT, fgT, true);
                if (tgT != 0 && tgT != myT && tgT != fgT) aTg = AttachThreadInput(myT, tgT, true);

                SetForegroundWindow(hwnd);
                BringWindowToTop(hwnd);
            } finally {
                if (aFg) AttachThreadInput(myT, fgT, false);
                if (aTg) AttachThreadInput(myT, tgT, false);
            }

            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs) {
                if (GetForegroundWindow() == hwnd) { Thread.Sleep(50); return true; }
                Thread.Sleep(20);
            }
            Log("ActivateAndWait: Focus failed.");
            return false;
        }

        // 앞 창이 보낼 창이거나 같은 프로그램의 창인가. 같은 카카오톡의 다른 대화방은 구분하지 않는다(다시 확인하지 않기로 결정)
        private static bool VerifyTargetActive(IntPtr expectedTarget, uint expectedPid) {
            IntPtr currentFg = GetForegroundWindow();
            if (currentFg == IntPtr.Zero) return false;
            if (currentFg == expectedTarget) return true;
            uint currentPid;
            GetWindowThreadProcessId(currentFg, out currentPid);
            return currentPid == expectedPid;
        }

        // 창을 가진 프로세스의 이름(확장자 없음). 읽지 못하면 빈 글. 훅에서도 부르므로 느린 Process 클래스를 쓰지 않는다
        internal static string GetWindowProcessName(IntPtr hwnd) {
            if (hwnd == IntPtr.Zero) return "";
            IntPtr hProc = IntPtr.Zero;
            try {
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0) return "";
                hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero) return "";
                StringBuilder sbExe = new StringBuilder(260);
                int cap = sbExe.Capacity;
                if (!QueryFullProcessImageName(hProc, 0, sbExe, ref cap)) return "";
                return Path.GetFileNameWithoutExtension(sbExe.ToString());
            } catch { return ""; }
            finally { if (hProc != IntPtr.Zero) CloseHandle(hProc); }
        }

        private static string GetForegroundProcessName() {
            try {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return "알 수 없는 앱";
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0) return "알 수 없는 앱";
                using (var p = System.Diagnostics.Process.GetProcessById((int)pid)) {
                    return p.ProcessName;
                }
            } catch {
                return "알 수 없는 앱";
            }
        }

        private static string WindowClass(IntPtr h) { StringBuilder sb = new StringBuilder(256); GetClassName(h, sb, 256); return sb.ToString(); }   // 읽지 못하면 빈 글
        private static string WindowTitle(IntPtr h) { StringBuilder sb = new StringBuilder(256); GetWindowText(h, sb, 256); return sb.ToString(); }
        private static string ClassOf(IntPtr h) { StringBuilder sb = new StringBuilder(256); return h == IntPtr.Zero ? "-" : GetClassName(h, sb, 256) > 0 ? sb.ToString() : "?"; }

        // 상대 창이 멈춰도 전송이 끝없이 기다리지 않게 한다. 답이 오면 바로 돌아온다. false = 시간 안에 답이 없음
        private static bool Ask(IntPtr h, uint msg, IntPtr w, IntPtr l, out IntPtr r, uint ms = 5000) { return SendMessageTimeout(h, msg, w, l, 2, ms, out r) != IntPtr.Zero; }

        private static bool PollUntil(Func<bool> condition, int timeoutMs, int intervalMs = 10) {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs) {
                if (condition()) return true;
                Thread.Sleep(intervalMs);
            }
            return false;
        }

        private static bool PhysicalKey(byte vk) {
            ushort sc = (ushort)MapVirtualKey(vk, 0);
            INPUT[] ins = new INPUT[2];
            ins[0].type = INPUT_KEYBOARD; ins[0].U.ki.wScan = sc; ins[0].U.ki.dwFlags = KEYEVENTF_SCANCODE;
            ins[1].type = INPUT_KEYBOARD; ins[1].U.ki.wScan = sc; ins[1].U.ki.dwFlags = KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP;
            return SendInputs(ins);
        }

        private static bool ComboKey(byte mod, byte key) {
            ushort sm = (ushort)MapVirtualKey(mod, 0), sk = (ushort)MapVirtualKey(key, 0);
            INPUT[] ins = new INPUT[4];
            ins[0].type = INPUT_KEYBOARD; ins[0].U.ki.wScan = sm; ins[0].U.ki.dwFlags = KEYEVENTF_SCANCODE;
            ins[1].type = INPUT_KEYBOARD; ins[1].U.ki.wScan = sk; ins[1].U.ki.dwFlags = KEYEVENTF_SCANCODE;
            ins[2].type = INPUT_KEYBOARD; ins[2].U.ki.wScan = sk; ins[2].U.ki.dwFlags = KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP;
            ins[3].type = INPUT_KEYBOARD; ins[3].U.ki.wScan = sm; ins[3].U.ki.dwFlags = KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP;
            return SendInputs(ins);
        }

        private static void ReleaseModifiers() {
            byte[] mods = {0xA2,0xA3,0xA4,0xA5,0xA0,0xA1,0x5B,0x5C,0x12,0x11,0x10};
            foreach (byte m in mods) {
                ushort sc = (ushort)MapVirtualKey(m, 0);
                INPUT[] ins = new INPUT[1];
                ins[0].type = INPUT_KEYBOARD; ins[0].U.ki.wScan = sc; ins[0].U.ki.dwFlags = KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP;
                SendInputs(ins);
            }
        }

        // true = 입력이 모두 들어감. 상대 프로그램이 받았다는 뜻은 아니다
        private static bool SendInputs(INPUT[] ins) { return SendInputsCount(ins) == ins.Length; }

        private static uint SendInputsCount(INPUT[] ins) {
            uint n = 0; bool done = false;
#if PASTES_TEST
            if (TestSendInput != null) { n = TestSendInput(ins.Length); done = true; }
#endif
            if (!done) { GuardExternal("SendInput"); n = SendInput((uint)ins.Length, ins, Marshal.SizeOf(typeof(INPUT))); }
            if (n != ins.Length) Log("SendInput accepted " + n + "/" + ins.Length + " events.");
            return n;
        }

        // 예전 버전이 잠금값에 주소를 써 넣어 며칠짜리 값이 남은 PC를 기본값으로 되돌린다. 1시간 이하는 건드리지 않는다.
        private const int LOCK_DEFAULT_MS = 200000;   // Windows 기본값
        private static bool LockNeedsRestore(uint ms) { return ms > 3600000; }

        private static void RestoreForegroundLock() {
            try {
                uint before = 0, after = 0;
                if (!SystemParametersInfo(SPI_GETFOREGROUNDLOCKTIMEOUT, 0, ref before, 0) || !LockNeedsRestore(before)) return;
                GuardExternal("SetForegroundLockTimeout");
                bool ok = SystemParametersInfoValue(SPI_SETFOREGROUNDLOCKTIMEOUT, 0, new IntPtr(LOCK_DEFAULT_MS), 0);
                SystemParametersInfo(SPI_GETFOREGROUNDLOCKTIMEOUT, 0, ref after, 0);
                Log("ForegroundLockTimeout: " + before + " -> " + after + (ok && after == LOCK_DEFAULT_MS ? " (restored)" : " (refused, retry at next start)"));
            } catch (Exception ex) { Log("ForegroundLockTimeout restore: " + ex.Message); }
        }

        #endregion

        #region 15 대기열 편집·복원·지연 삭제
        // 역할: 대기열에서 지우기, 옮기기, 되살리기, 비우기와 미뤄 둔 파일 삭제.
        // 시작점: DeletePhotos, MovePhoto, RestoreDeletedImage, ClearAccumulatedQueueWorkflow, CommitSentScope, RecallLastBatch
        // 주의: 복원 기록과 삭제 예약은 대기열을 바꾸는 것과 같은 잠금 안에서 한다.

        // 같은 경로, 그다음 저장이 끝난 이름만 본다. 못 찾으면 다른 사진을 건드리지 않는다(호출자가 _accumLock 보유)
        private static int FindPhotoLocked(string path) {
            foreach (string cand in PhotoPathCandidates(path)) { int i = _accumulatedImagePaths.IndexOf(cand); if (i >= 0) return i; }
            return -1;
        }

        internal static bool DeletePhoto(string path, out bool saving) {
            int savingCount; bool ok = DeletePhotos(new string[] { path }, out savingCount) > 0;
            saving = savingCount > 0;
            return ok;
        }

        // 여러 장을 한 번에 지우고 지운 수를 돌려준다. 되돌리기는 마지막 한 번분만 기억한다
        internal static int DeletePhotos(System.Collections.Generic.IEnumerable<string> paths, out int saving) {
            int removed = 0; saving = 0;
            lock (_accumLock) {
                System.Collections.Generic.HashSet<int> targets = new System.Collections.Generic.HashSet<int>();
                foreach (string p in paths) { int i = FindPhotoLocked(p); if (i >= 0) targets.Add(i); }
                if (targets.Count == 0) return 0;
                System.Collections.Generic.List<string> left = new System.Collections.Generic.List<string>();
                System.Collections.Generic.List<DeletedPhoto> record = new System.Collections.Generic.List<DeletedPhoto>();
                for (int i = 0; i < _accumulatedImagePaths.Count; i++) {
                    string real = _accumulatedImagePaths[i];
                    if (!targets.Contains(i)) { left.Add(real); continue; }
                    removed++;
                    if (IsSavingPath(real)) saving++;   // 저장 중이던 사진은 되돌릴 파일이 없다. 자리를 셀 때도 뺀다
                    else record.Add(new DeletedPhoto { Index = left.Count + record.Count, Path = real });
                }
                _accumulatedImagePaths.Clear(); _accumulatedImagePaths.AddRange(left);
                _lastDeleted = record;
                if (left.Count == 0) ResetDedupCache();   // 비었는지 본 것과 같은 잠금에서 한다
            }
            PersistEmergencyQueue();
            RefreshTray();
            return removed;
        }

        private static string FirstDeletedPath() { lock (_accumLock) return _lastDeleted.Count > 0 ? _lastDeleted[0].Path : null; }
        private static void ForgetDeletedPlacesLocked() { foreach (DeletedPhoto d in _lastDeleted) d.Index = int.MaxValue; }

        // step이 0이 아니면 지금 자리에서 그만큼, 0이면 before 앞으로(null이면 맨 뒤) 옮긴다. 화면이 본 번호는 쓰지 않는다
        internal static void MovePhoto(string path, int step, string before) {
            lock (_accumLock) {
                int from = FindPhotoLocked(path); if (from < 0) return;
                int to = step != 0 ? from + step : before == null ? _accumulatedImagePaths.Count - 1 : FindPhotoLocked(before);
                if (step == 0 && before != null && to > from) to--;
                if (to < 0 || to >= _accumulatedImagePaths.Count || to == from) return;
                string real = _accumulatedImagePaths[from]; _accumulatedImagePaths.RemoveAt(from); _accumulatedImagePaths.Insert(to, real);
            }
            PersistEmergencyQueue();
        }

        // 마지막에 지운 사진 되살리기 — 트레이와 대시보드(Ctrl+Z)가 함께 쓴다. 자리가 없어 못 넣은 사진은 기록에 남겨 다시 할 수 있다
        private static void RestoreDeletedImage() {
            int restored = 0, gone = 0, noRoom;
            lock (_accumLock) {
                System.Collections.Generic.List<DeletedPhoto> left = new System.Collections.Generic.List<DeletedPhoto>();
                foreach (DeletedPhoto d in _lastDeleted) {
                    if (!File.Exists(d.Path)) { gone++; continue; }   // 잠금 안에서 확인한다. 미뤄 둔 삭제가 그사이 지울 수 있다
                    if (!_accumulatedImagePaths.Contains(d.Path)) {
                        int at = d.Index == int.MaxValue ? d.Index : d.Index - gone;   // 앞자리의 사진이 사라졌으면 그만큼 당긴다
                        if (_accumulatedImagePaths.Count >= MAX_QUEUE) { left.Add(new DeletedPhoto { Index = at, Path = d.Path }); continue; }
                        _accumulatedImagePaths.Insert(Math.Min(at, _accumulatedImagePaths.Count), d.Path);
                    }
                    restored++;
                }
                _lastDeleted = left; noRoom = left.Count;
            }
            if (restored == 0) {
                if (noRoom > 0) ShowRestoreFullNotice();
                else if (gone > 0) ShowBalloon("되돌리지 못했습니다", "사진 파일이 이미 지워졌습니다.", ToolTipIcon.Warning, 1500);
                else ShowBalloon("되돌릴 사진이 없습니다", "", ToolTipIcon.Warning, 1500);
                return;
            }
            PersistEmergencyQueue();
            RefreshTray();
            string note = (noRoom > 0 ? "자리가 없어 " + noRoom + "장은 돌아오지 못했습니다(최대 " + MAX_QUEUE + "장)." : "") + (gone > 0 ? (noRoom > 0 ? "\n" : "") + "파일이 없는 " + gone + "장은 뺐습니다." : "");
            ShowBalloon(restored == 1 ? "지운 사진을 되돌렸습니다" : "지운 사진 " + restored + "장을 되돌렸습니다", note, noRoom > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info, note == "" ? 1000 : 2000);
            RefreshDashboard();
        }

        // 모두 비우기(Shift+F4, 트레이, 대시보드). 파일은 바로 지우지 않고 복원 시간이 지난 뒤에 지운다
        public static void ClearAccumulatedQueueWorkflow() {
            if (Interlocked.CompareExchange(ref _isProcessing, GATE_WORK, GATE_FREE) != GATE_FREE) return;
            IsWorkflowRunning = true;
            RefreshTray();
            
            try {
                Log("ClearAccumulatedQueueWorkflow: Clearing all accumulated images (recoverable)...");
                int clearedCount = 0;
                // 바로 지우지 않는다. 보낸 사진과 같은 기록에 넣어 UNDO_SECONDS 동안 묶음 복원으로 되살릴 수 있다
                System.Collections.Generic.List<string> pathsToDelete = null;
                long deleteId = 0;
                int savingCancelled = 0;
                lock (_accumLock) {
                    // 저장 중인 자리는 복원할 파일이 없다. 저장이 끝나면 저장 작업이 그 파일을 지운다
                    System.Collections.Generic.List<string> done = new System.Collections.Generic.List<string>();
                    foreach (string path in _accumulatedImagePaths) { if (IsSavingPath(path)) savingCancelled++; else done.Add(path); }
                    clearedCount = done.Count;
                    if (clearedCount > 0) {
                        pathsToDelete = done;
                        deleteId = RememberBatchLocked(done, true);
                    }
                    _accumulatedImagePaths.Clear(); ForgetDeletedPlacesLocked();
                    ResetDedupCache();   // 같은 사진을 다시 캡처할 수 있게
                }
                PersistEmergencyQueue();

                if (pathsToDelete != null) StartDelayedDelete(pathsToDelete, deleteId, UNDO_DELETE_MS, "ClearAccumulatedQueueWorkflow", false);

                if (clearedCount > 0)
                    ShowBalloon("사진 " + clearedCount + "장을 비웠습니다", UNDO_SECONDS + "초 안에 대시보드나 트레이에서 복원할 수 있습니다"
                        + (savingCancelled > 0 ? string.Format("\n저장 중이던 {0}장은 복원되지 않습니다.", savingCancelled) : ""), ToolTipIcon.Info, 1500);
                else if (savingCancelled > 0)
                    ShowBalloon("저장 중이던 사진 " + savingCancelled + "장을 취소했습니다", "복원되지 않습니다."
                        + ((_lastSentBatch != null && IsWithinUndoTime(_lastSentAt)) ? " '대기열에 복원'은 그 전에 보내거나 비운 사진에 적용됩니다." : ""), ToolTipIcon.Info, 1500);
                else
                    ShowBalloon("비울 사진이 없습니다", "", ToolTipIcon.Info, 1000);
                PlaySound(false);
                RefreshDashboard();
            }
            catch (Exception ex) {
                Log("ClearAccumulatedQueueWorkflow Error: " + ex.ToString());
            }
            finally {
                IsWorkflowRunning = false;
                RefreshTray();
                Interlocked.Exchange(ref _isProcessing, GATE_FREE);
            }
        }

        // 보낸 사진을 빼고, 같은 잠금 안에서 복원 기록과 삭제 예약까지 마친다. 틈이 있으면 앞선 예약이 다시 쓰는 파일을 지울 수 있다
        private static void CommitSentScope(System.Collections.Generic.List<string> sent, int delayMs, string tag) {
            long id;
            lock (_accumLock) {
                foreach (string p in sent) _accumulatedImagePaths.Remove(p);
                if (_accumulatedImagePaths.Count == 0) ResetDedupCache();   // 같은 사진을 다시 캡처할 수 있게
                ForgetDeletedPlacesLocked();
                id = RememberBatchLocked(sent, false);
            }
            StartDelayedDelete(sent, id, delayMs, tag, true);
        }

        // 복원 기록과 삭제 예약을 함께 남긴다. 대기열에서 빼는 것과 같은 _accumLock 안에서 부른다. 틈이 있으면 앞선 예약이 파일을 지울 수 있다
        private static long RememberBatchLocked(System.Collections.Generic.List<string> paths, bool cleared) {
            _lastSentBatch = new System.Collections.Generic.List<string>(paths);
            _lastSentAt = DateTime.Now; _lastBatchCleared = cleared;
            return ClaimDeleteLocked(paths);
        }

        private static bool IsWithinUndoTime(DateTime at) { return (DateTime.Now - at).TotalSeconds <= UNDO_SECONDS; }

        // 지금 대기열에 복원할 수 있는 사진 수(직전 전송·비우기)
        private static int UndoableCount() { lock (_accumLock) return _lastSentBatch != null && IsWithinUndoTime(_lastSentAt) ? _lastSentBatch.Count : 0; }

        // 대기열에 복원: 직전에 보내거나 비운 묶음을 UNDO_SECONDS 안에 맨 뒤로 되돌린다. 한 장씩 지운 것은 RestoreDeletedImage가 맡는다
        public static void RecallLastBatch() {
            // 목록과 시각은 한 쌍으로 읽는다. 따로 읽으면 옛 목록에 새 시각이 붙을 수 있다
            System.Collections.Generic.List<string> batch; DateTime batchAt;
            lock (_accumLock) { batch = _lastSentBatch; batchAt = _lastSentAt; }
            if (batch != null && batch.Count > 0) {
                if (IsWithinUndoTime(batchAt)) {
                    int restoredCount = 0, already = 0, gone = 0;
                    System.Collections.Generic.List<string> noRoom = new System.Collections.Generic.List<string>();
                    lock (_accumLock) {
                        foreach (string path in batch) {
                            if (_accumulatedImagePaths.Contains(path)) { _deleteOwner.Remove(path); already++; continue; }
                            // 파일이 이미 없으면 건너뛴다
                            if (!File.Exists(path)) { gone++; continue; }
                            if (_accumulatedImagePaths.Count >= MAX_QUEUE) { noRoom.Add(path); continue; }   // 가득 찼다
                            _accumulatedImagePaths.Add(path); _deleteOwner.Remove(path);   // 앞서 예약한 삭제를 거둔다(다시 지운 뒤 Ctrl+Z가 되도록)
                            restoredCount++;
                        }
                    }
                    // 그사이 새로 보냈으면 그 기록은 건드리지 않는다. 자리가 없어 못 넣은 사진은 기록에 남겨 다시 복원할 수 있다
                    if (restoredCount > 0 || noRoom.Count > 0)
                        Interlocked.CompareExchange(ref _lastSentBatch, noRoom.Count > 0 ? noRoom : null, batch);
                    if (restoredCount > 0) {
                        PersistEmergencyQueue();
                        PlaySound(true);
                        if (TrayApplicationContext.Instance != null) {
                            TrayApplicationContext.Instance.InvokeSetIcon();
                            RefreshDashboard();
                        }
                        string note = "";
                        if (noRoom.Count > 0) note += string.Format("\n자리가 없어 {0}장은 돌아오지 못했습니다(최대 {1}장).", noRoom.Count, MAX_QUEUE);
                        if (gone > 0) note += string.Format("\n파일이 없는 {0}장은 뺐습니다.", gone);
                        ShowBalloon("사진 " + restoredCount + "장이 대기열로 돌아왔습니다", note.TrimStart('\n'), noRoom.Count > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info, 2000);
                        Log(string.Format("RecallLastBatch: Restored {0} files to queue.", restoredCount)
                            + (noRoom.Count + gone + already > 0 ? string.Format(" (noRoom={0}, gone={1}, already={2})", noRoom.Count, gone, already) : ""));
                    } else if (noRoom.Count > 0) {
                        ShowRestoreFullNotice();
                    } else if (gone > 0 && already == 0) {
                        ShowBalloon("복원하지 못했습니다", "사진 파일이 이미 지워졌습니다.", ToolTipIcon.Warning, 1500);
                    } else {
                        ShowBalloon("복원할 사진이 없습니다", gone > 0 ? "이미 대기열에 있거나 파일이 지워졌습니다." : "모두 이미 대기열에 있습니다.", ToolTipIcon.Warning, 1500);
                    }
                } else {
                    ShowBalloon("복원할 시간이 지났습니다", "보내거나 비운 뒤 " + UNDO_SECONDS + "초까지 복원할 수 있습니다.", ToolTipIcon.Warning, 1500);
                }
            } else {
                ShowBalloon("복원할 사진이 없습니다", "보내거나 비운 기록이 없습니다.", ToolTipIcon.Warning, 1500);
            }
        }

        private static long ClaimDeleteLocked(System.Collections.Generic.List<string> paths) {   // 호출자가 _accumLock 보유
            long id = Interlocked.Increment(ref _deleteSeq);
            foreach (string p in paths) _deleteOwner[p] = id;
            return id;
        }

        // delayMs 뒤에 파일을 지운다. 그사이 복원했거나 다른 예약(id)이 맡은 파일은 건너뛴다
        private static void StartDelayedDelete(System.Collections.Generic.List<string> paths, long id, int delayMs, string tag, bool perFileLog) {
            if (paths == null || paths.Count == 0) return;
            System.Collections.Generic.List<string> mine = new System.Collections.Generic.List<string>(paths);
            Thread t = new Thread(() => {
                try {
                    Log(string.Format("{0}: Waiting {1}s to clean {2} sent images...", tag, delayMs / 1000, mine.Count));
                    Thread.Sleep(delayMs);
                    int cleaned = 0, failed = 0;
                    foreach (string path in mine) {
                        bool done = false, restored = false;
                        try {
                            lock (_accumLock) {
                                long owner;
                                if (!_deleteOwner.TryGetValue(path, out owner) || owner != id) continue;   // 나중 예약이 맡는다
                                _deleteOwner.Remove(path);
                                if (_accumulatedImagePaths.Contains(path)) restored = true;   // 복원되어 대기열에 돌아온 사진
                                else if (File.Exists(path)) { File.Delete(path); done = true; }   // 잠금 안에서는 한 번만 지운다. 기다렸다 다시 하는 것은 잠금 밖에서
                            }
                        } catch { failed++; }
                        if (restored) Log(tag + ": Skipping deletion of restored path: " + Path.GetFileName(path));
                        else if (done) { cleaned++; if (perFileLog) Log(tag + ": Cleaned cached file: " + Path.GetFileName(path)); }
                    }
                    Log(string.Format("{0}: Cleanup complete.{1}", tag, failed > 0 ? " (" + failed + " locked, left in tmp)" : ""));
                } catch (Exception ex) {
                    Log(tag + " Error: " + ex.Message);
                }
            });
            t.IsBackground = true;
            try { t.Start(); } catch (Exception ex) { Log(tag + ": delete thread start failed: " + ex.Message); }   // 시작하지 못해도 부른 쪽은 계속한다
        }

        #endregion

        #region 16 대기열 저장과 시작할 때 복구
        // 역할: 대기열을 파일에 적고, 다시 시작할 때 되살린다.
        // 시작점: PersistEmergencyQueue, RecoverEmergencyQueue
        // 주의: 파일은 셋이다. 기본 목록, 50장을 넘은 보관 목록, 기본 목록을 읽지 못한 실행의 별도 목록(.session).

        // 대기열이 바뀔 때마다 부른다. 0.5초 안에 또 부르면 모아서 한 번 쓴다
        private static void PersistEmergencyQueue() {
            bool runNow = false;
            lock (_persistLock) {
                _persistDirty = true;
                if ((DateTime.Now - _lastPersistAt).TotalMilliseconds >= PERSIST_DEBOUNCE_MS) {
                    _lastPersistAt = DateTime.Now;
                    _persistDirty = false;
                    runNow = true;
                } else {
                    // 0.5초 안에 또 바뀌었다. 마지막 상태를 타이머가 쓴다
                    if (_persistDebounceTimer == null) {
                        _persistDebounceTimer = new System.Threading.Timer(_ => { try { FlushPendingPersist(); } catch { } }, null, PERSIST_DEBOUNCE_MS, System.Threading.Timeout.Infinite);
                    } else {
                        try { _persistDebounceTimer.Change(PERSIST_DEBOUNCE_MS, System.Threading.Timeout.Infinite); } catch { }
                    }
                }
            }
            if (runNow) PersistEmergencyQueueImmediate();
        }

        public static void FlushPendingPersist() {
            bool dirty;
            lock (_persistLock) {
                dirty = _persistDirty;
                if (dirty) { _persistDirty = false; _lastPersistAt = DateTime.Now; }
            }
            if (dirty) PersistEmergencyQueueImmediate();
        }

        // 지금 목록을 바로 쓴다. true = 파일에 적혔거나 더 새 목록이 이미 적혔음
        private static bool PersistEmergencyQueueImmediate() {
            string[] snapshot; long seq;
            lock (_accumLock) {
                snapshot = _accumulatedImagePaths.ToArray();
                seq = ++_persistSeqTaken;
            }
            lock (_persistLock) {
                if (seq < _persistSeqWritten) return true;   // 더 새 목록이 이미 쓰였다
                // 기본 목록을 읽지 못한 실행에서는 기본 목록을 두고 별도 파일에 저장한다. 다음 시작 때 기본, 별도, 보관 순서로 합친다
                string target = _mainListUntrusted ? SessionListPath : _emergencyQueuePath;
                if (_mainListUntrusted && !_untrustedLogged) { _untrustedLogged = true; Log("PersistEmergencyQueue: main list untrusted — this run is saved to the session list."); }
                bool ok = WriteOrDeleteList(target, BuildPersistList(snapshot));
                if (ok && !_mainListUntrusted && !_sessionUnread) { try { if (File.Exists(SessionListPath)) File.Delete(SessionListPath); } catch { } }   // 읽지 못한 별도 목록은 지우지 않는다
                if (ok) _persistSeqWritten = seq;
                return ok;
            }
        }

        private static System.Collections.Generic.List<string> BuildPersistList(string[] snapshot) {
            System.Collections.Generic.List<string> body = new System.Collections.Generic.List<string>();
            if (_mainListUntrusted && _sessionCarry != null) body.AddRange(_sessionCarry);   // 앞서 남은 별도 저장분을 잃지 않게 이어 붙인다
            foreach (string s in snapshot) if (!body.Contains(s)) body.Add(s);
            return body;
        }

        // 임시 파일에 다 쓴 뒤 바꾼다. 실패하면 예전 목록을 그대로 두고 false
        internal static bool WriteListAtomic(string path, string[] lines) {
            string tmp = path + ".tmp";
            try {
                File.WriteAllLines(tmp, lines, Encoding.UTF8);
                if (!File.Exists(path)) File.Move(tmp, path);
                else {
                    try { File.Replace(tmp, path, null); }
                    catch (IOException) { File.Copy(tmp, path, true); File.Delete(tmp); Log("List write: Replace failed, overwritten by copy (" + Path.GetFileName(path) + ")."); }   // 먼저 지우지 않고 덮어쓴다
                }
                return true;
            } catch (Exception ex) {
                Log("List write FAIL (" + Path.GetFileName(path) + "): " + ex.Message);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return false;
            }
        }

        // true = 읽었거나 파일이 없음(빈 목록), false = 있는데 읽지 못함
        internal static bool TryReadList(string path, out System.Collections.Generic.List<string> lines) {
            lines = new System.Collections.Generic.List<string>();
            try {
                foreach (string raw in File.ReadAllLines(path)) { string q = raw.Trim(); if (q.Length > 0 && !lines.Contains(q)) lines.Add(q); }
                return true;
            } catch (FileNotFoundException) { return true; }   // 파일이 없을 때만 빈 목록으로 본다. File.Exists는 권한이 없는 것과 구분하지 못한다
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex) { Log("List read FAIL (" + Path.GetFileName(path) + "): " + ex.Message); return false; }
        }

        // 복구할 때 50장을 넘은 사진의 목록. 대기열에는 넣지 않고 지우지도 않으며, 다음 시작 때 자리가 있으면 돌려놓는다
        private static string OverflowListPath { get { return _emergencyQueuePath + ".overflow"; } }
        private static string SessionListPath { get { return _emergencyQueuePath + ".session"; } }   // 기본 목록을 읽지 못한 실행의 저장분

        private static bool SameList(System.Collections.Generic.List<string> a, System.Collections.Generic.List<string> b) {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private static bool WriteOrDeleteList(string path, System.Collections.Generic.List<string> lines) {
            if (lines.Count > 0) return WriteListAtomic(path, lines.ToArray());
            try { if (File.Exists(path)) File.Delete(path); return true; } catch (Exception ex) { Log("List delete FAIL (" + Path.GetFileName(path) + "): " + ex.Message); return false; }
        }

        // 지난 실행의 대기열을 되살린다. 단축키와 트레이가 준비되기 전에 한 번 부른다
        private static void RecoverEmergencyQueue() {
            try {
                System.Collections.Generic.List<string> main, kept, session;
                bool mainOk = TryReadList(_emergencyQueuePath, out main);
                bool keptOk = TryReadList(OverflowListPath, out kept);
                bool sessionOk = TryReadList(SessionListPath, out session);
                if (!sessionOk) { _cleanupBlocked = true; _sessionUnread = true; }
                if (!mainOk || !keptOk || !sessionOk) {   // 읽지 못한 목록이 있으면 이번 실행에서는 임시 사진을 지우거나 그 목록을 덮어쓰지 않는다
                    _cleanupBlocked = true;
                    Log("Salvation: list unreadable (main=" + mainOk + ", kept=" + keptOk + ", session=" + sessionOk + ") — startup cleanup and list overwrite suspended this run.");
                    _recoveryNotice = "복구 목록을 읽지 못해 이전 대기열 복구를 보류했습니다. 사진 파일은 지우지 않았고, 다음 실행 때 다시 확인합니다.";
                    ShowBalloon("사진 복구를 미뤘습니다", _recoveryNotice, ToolTipIcon.Warning, 2500);
                }
                if (!mainOk) {
                    // 기본 목록을 읽지 못하면 몇 자리가 남았는지 알 수 없다. 예전 사진을 섞지 않고 이번에 모은 사진만 쓴다
                    _mainListUntrusted = true;
                    if (sessionOk) _sessionCarry = session;
                    return;
                }
                foreach (string s in session) if (!main.Contains(s)) main.Add(s);   // 기본 목록 뒤에 붙인다
                if (main.Count == 0 && kept.Count == 0) return;
                int n, fromKept;
                System.Collections.Generic.List<string> overflow = new System.Collections.Generic.List<string>();
                lock (_accumLock) {
                    n = AppendRecoveredLocked(main, overflow);
                    fromKept = AppendRecoveredLocked(kept, overflow);   // 보관했던 사진은 맨 뒤
                }
                bool keptSaved = SaveRecoveredOverflow(overflow, kept, keptOk, fromKept > 0);
                ReportRecovery(n + fromKept, fromKept, overflow.Count, keptSaved);
            } catch (Exception ex) {
                Log("Salvation Recover Error: " + ex.Message);
            }
        }

        // 있는 파일만 차례로 넣고 넣은 수를 돌려준다. 50장을 넘는 것은 overflow에 담는다(호출자가 _accumLock 보유)
        private static int AppendRecoveredLocked(System.Collections.Generic.List<string> from, System.Collections.Generic.List<string> overflow) {
            int added = 0;
            foreach (string p in from) {
                if (!File.Exists(p) || _accumulatedImagePaths.Contains(p) || overflow.Contains(p)) continue;
                if (_accumulatedImagePaths.Count >= MAX_QUEUE) { overflow.Add(p); continue; }
                _accumulatedImagePaths.Add(p);
                added++;
            }
            return added;
        }

        // 도중에 꺼져도 사진을 잃지 않는 순서로 쓴다. 보관에서 꺼낼 때는 기본 목록을 먼저, 보관으로 옮길 때는 보관 목록을 먼저 쓴다
        // true = 넘친 사진이 보관 목록에 적혀 있다
        private static bool SaveRecoveredOverflow(System.Collections.Generic.List<string> overflow, System.Collections.Generic.List<string> kept, bool keptOk, bool fromKeptUsed) {
            bool keptChanged = keptOk && !SameList(overflow, kept);
            bool keptSaved = !keptChanged;
            if (fromKeptUsed) {
                if (PersistEmergencyQueueImmediate() && keptChanged && !_mainListUntrusted) keptSaved = WriteOrDeleteList(OverflowListPath, overflow);   // 기본 목록을 읽지 못했으면 보관 목록도 그대로 둔다
            } else if (keptChanged) {
                keptSaved = WriteOrDeleteList(OverflowListPath, overflow);
                if (!keptSaved && overflow.Count > 0) { _mainListUntrusted = true; _cleanupBlocked = true; }
            }
            return keptSaved;
        }

        private static void ReportRecovery(int n, int fromKept, int overflow, bool keptSaved) {
            Log("Salvation: Successfully recovered " + n + " queued images." + (fromKept > 0 ? " (" + fromKept + " from kept list)" : "")
                + (overflow > 0 ? " (" + overflow + " over cap " + (keptSaved ? "kept aside" : "left in previous list") + ")" : ""));
            if (n > 0) {
                string msg = string.Format("지난번에 모아 둔 사진 {0}장을 대기열에 다시 넣었습니다.", n)
                    + (overflow == 0 ? "" : keptSaved ? string.Format("\n한도를 넘은 {0}장은 보관했습니다(자리가 나면 다음 실행 때 복구).", overflow)
                                                         : string.Format("\n한도를 넘은 {0}장은 이번 실행에서 대기열에 넣지 않았습니다(기존 목록 유지).", overflow));
                _recoveryNotice = _recoveryNotice == null ? msg : _recoveryNotice + "\n" + msg;   // 아직 트레이가 없어 시작 안내에 합친다
                ShowBalloon("모아 둔 사진을 복구했습니다", msg, ToolTipIcon.Info, 2000);
            }
        }

        // 시작할 때 지울 임시 사진. 한 시간이 지났고 대기열과 보관 목록에 없는 것만
        internal static System.Collections.Generic.List<string> StartupCleanupTargets(string dir, DateTime cutoff) {
            System.Collections.Generic.List<string> del = new System.Collections.Generic.List<string>();
            if (_cleanupBlocked) { Log("Startup cleanup skipped — recovery list could not be trusted this run."); return del; }   // 남겨야 할 사진을 모르면 지우지 않는다
            System.Collections.Generic.List<string> kept, session;
            if (!TryReadList(OverflowListPath, out kept) || !TryReadList(SessionListPath, out session)) { Log("Startup cleanup skipped — kept/session list unreadable."); return del; }
            System.Collections.Generic.HashSet<string> keep;
            lock (_accumLock) keep = new System.Collections.Generic.HashSet<string>(_accumulatedImagePaths, StringComparer.OrdinalIgnoreCase);
            foreach (string o in kept) keep.Add(o);
            foreach (string o in session) keep.Add(o);
            foreach (string p in Directory.GetFiles(dir)) {
                try {
                    string ext = Path.GetExtension(p).ToLower();
                    if (ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp" || ext == ".gif") {
                        if (keep.Contains(p)) continue;   // 대기열이나 보관 목록에 있다
                        if (File.GetLastWriteTime(p) < cutoff) del.Add(p);
                    }
                } catch { }
            }
            return del;
        }

        // 보안 프로그램이 잡고 있으면 조금씩 기다리며 최대 세 번 지워 본다
        private static void SafeDeleteFile(string path) {
            for (int attempt = 0; attempt < 3; attempt++) {
                try {
                    if (File.Exists(path)) {
                        File.Delete(path);
                        return;
                    }
                    return;
                } catch (IOException) {
                    Thread.Sleep(50 * (attempt + 1));
                } catch {
                    return;   // 다른 오류는 다시 해도 같다
                }
            }
            Log("SafeDeleteFile: 3회 재시도 후에도 삭제 실패 — " + Path.GetFileName(path));
        }

        #endregion

        #region 17 알림과 이력, 소리
        // 역할: 알림 창, 알림 이력, 소리.
        // 시작점: Notices.Post, ShowBalloon(일반 안내), NoticeGotDib·NoticeGotFile(사진 모음), 11의 SendReport(전송 결과)
        // 알림을 추가할 때: 있는 종류(NoticeKind)로 되면 부르는 곳만. 새 종류면 NoticeKind, NoticeWindow의 그림, 19의 맨 위 줄도

        // 일반 안내. 전송 결과·사진 모음·저장 실패는 Notices/SendReport를 직접 쓴다. 제목의 글자로 종류를 정하지 않는다.
        public static void ShowBalloon(string title, string text, ToolTipIcon icon, int timeout) {
            bool warn = icon == ToolTipIcon.Warning || icon == ToolTipIcon.Error;
            try { Notices.Post(warn ? NoticeKind.Warn : NoticeKind.Info, title, text, Math.Max(timeout, warn ? 2200 : 800), warn); } catch { }
        }

        // 여러 곳에서 같은 글로 알리는 것. 소리와 로그는 부르는 쪽이 낸다
        private static void ShowQueueFullNotice() { ShowBalloon("더 모을 수 없습니다", "사진은 " + MAX_QUEUE + "장까지 모을 수 있습니다. 먼저 보내거나 지워 주세요.", ToolTipIcon.Warning, 1500); }
        private static void ShowRestoreFullNotice() { ShowBalloon("되돌리지 못했습니다", "대기열이 가득 찼습니다(" + MAX_QUEUE + "장).", ToolTipIcon.Warning, 1500); }
        private static void ShowSaveFailedNotice() { Notices.Post(NoticeKind.Bad, "사진을 저장하지 못했습니다", "대기열에 들어가지 않았습니다. 다시 캡처하거나 복사해서 모으세요.", 0); }

        private static void UpdateWfProgress(int percent) { Notices.SetProgress(percent); }

        public static void AddHistory(string msg) {
            string entry = string.Format("[{0:HH:mm:ss}] {1}", DateTime.Now, msg);
            lock (_historyLock) {
                HistoryLog.Insert(0, entry);
                if (HistoryLog.Count > 10) HistoryLog.RemoveAt(10);
            }
        }

        private static void ShowHistory() {
            string list; lock (_historyLock) list = string.Join("\n\n", HistoryLog.ToArray());
            foreach (Form f in new System.Collections.ArrayList(Application.OpenForms)) if (f is TextForm && f.Text == "최근 알림") f.Close();   // 다시 열면 새 내용으로
            new TextForm("최근 알림", list.Length > 0 ? list : "아직 알림이 없습니다.").Show();
        }

        // 알림: 상태·사진·타이머는 하나, 창은 모니터마다 하나
        internal enum NoticeKind { Info, Warn, Got, Sending, Sent, Bad }

        internal sealed class Notice { public int Id; public NoticeKind Kind; public string Title, Text; public int HoldMs; public bool EndsSending; public DateTime At; }

        internal static class Notices {
            private const int FADE_IN = 150, FADE_OUT = 200, BAD_MS = 8000;
            public static volatile Notice LastFailure;   // 놓친 실패. "확인함"이나 다음 전송 성공 때만 지운다
            private static int _seq;
            // 아래는 UI 스레드에서만 읽고 쓴다
            private static Notice _cur, _back, _pending;   // _back = 진행 중인 전송(다른 안내가 끝나면 돌아감), _pending = 캡처가 끝난 뒤 보여 줄 알림
            private static Bitmap _thumb; private static int _thumbId, _progress, _captureGen;
            private static bool _capturing;
            private static long _in0, _hold0;
            private static readonly Stopwatch _clock = Stopwatch.StartNew();
            private static System.Windows.Forms.Timer _timer;
            private static readonly System.Collections.Generic.List<NoticeWindow> _wins = new System.Collections.Generic.List<NoticeWindow>();
            private static bool _watchDisplay;

            public static Notice Current { get { return _cur; } }
            public static Bitmap Thumb { get { return _cur != null && _thumbId == _cur.Id ? _thumb : null; } }
            public static int ProgressValue { get { return _progress; } }

            // 어느 스레드에서나 부른다. always = 알림을 꺼도 보임(실패는 항상 보임). 이력과 트레이 표시는 늘 남긴다.
            public static int Post(NoticeKind kind, string title, string text, int holdMs, bool always = false, bool endsSending = false) {
                Notice n = new Notice { Id = Interlocked.Increment(ref _seq), Kind = kind, Title = title, Text = text ?? "", HoldMs = kind == NoticeKind.Bad ? BAD_MS : holdMs, EndsSending = endsSending || kind == NoticeKind.Sent, At = DateTime.Now };
                if (kind == NoticeKind.Bad) LastFailure = n; else if (kind == NoticeKind.Sent) LastFailure = null;
                if (kind != NoticeKind.Sending) AddHistory(title + (n.Text.Length > 0 && kind != NoticeKind.Got ? " - " + n.Text.Replace("\n", " ") : ""));
                RefreshTray();
                bool visible = always || kind == NoticeKind.Bad || NotificationsEnabled;
                if (!OnUi(() => Show(n, visible)) && visible) TrayBalloon(n);
                return n.Id;
            }
            private static bool OnUi(Action a) {
                HotKeyForm f = HotKeyForm.Instance;
                if (f == null || !f.IsHandleCreated) return false;
                try { f.BeginInvoke(a); return true; } catch (InvalidOperationException) { return false; }
            }
            private static void TrayBalloon(Notice n) {
                try { if (MainTrayIcon != null && MainTrayIcon.Visible) MainTrayIcon.ShowBalloonTip(Math.Max(1000, n.HoldMs), n.Title, n.Text.Length > 0 ? n.Text : " ", n.Kind == NoticeKind.Bad || n.Kind == NoticeKind.Warn ? ToolTipIcon.Warning : ToolTipIcon.Info); } catch { }
            }
            // 늦게 끝난 사진은 자기 번호의 알림에만 들어간다
            public static void SetThumb(int id, Bitmap bmp) {
                if (!OnUi(() => {
                    if ((_cur != null && _cur.Id == id) || (_pending != null && _pending.Id == id)) { DropThumb(); _thumb = bmp; _thumbId = id; Redraw(); }
                    else bmp.Dispose();
                })) bmp.Dispose();
            }
            public static void SetProgress(int percent) { OnUi(() => { _progress = Math.Max(_progress, Math.Min(100, percent)); if (_cur != null && _cur.Kind == NoticeKind.Sending) Redraw(); }); }
            public static void ClearFailure() { LastFailure = null; RefreshTray(); }

            private static void Show(Notice n, bool visible) {
                if (n.Kind == NoticeKind.Sending) { _back = visible ? n : null; _progress = 0; }
                else if (n.EndsSending) { _back = null; if (_pending != null && _pending.Kind == NoticeKind.Sending) _pending = null; }
                if (Dash.Visible) Dash.Window.OnNotice(n);
                if (!visible) { if (n.EndsSending && _cur != null && _cur.Kind == NoticeKind.Sending) HideAll(); return; }   // 보내는 중에 알림을 껐을 때
                if (_capturing) {   // 캡처에 찍히지 않게 미룬다. 실패는 다른 안내에 밀리지 않는다
                    bool keepFailure = _pending != null && _pending.Kind == NoticeKind.Bad && n.Kind != NoticeKind.Bad && n.Kind != NoticeKind.Sent;
                    if (!keepFailure) _pending = n;
                    return;
                }
                if (_cur != null && n.Id < _cur.Id) return;
                Display(n);
            }
            private static void Display(Notice n) {
                bool fresh = _cur == null;
                _cur = n;
                if (_thumbId != n.Id) DropThumb();
                long now = _clock.ElapsedMilliseconds;
                if (fresh) _in0 = Ui.Animate ? now : now - FADE_IN;
                _hold0 = now;
                try {
                    if (fresh && !Dash.Visible) Ui.Refresh();   // 열린 대시보드의 색이 도중에 섞이지 않게
                    PlaceWindows(fresh);
                } catch (Exception ex) { Log("Notice show failed: " + ex.Message); TrayBalloon(n); }
                if (_timer == null) { _timer = new System.Windows.Forms.Timer(); _timer.Tick += (s, e) => Tick(); }
                Tick();
            }
            public static void WatchDisplay() {
                if (!_watchDisplay) { _watchDisplay = true; Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) => OnUi(() => { if (Dash.Visible) Dash.Window.ScreenChanged(); if (_cur != null) PlaceWindows(false); }); }
            }
            private static void PlaceWindows(bool fresh) {
                WatchDisplay();
                Screen[] all = Screens();
                while (_wins.Count > all.Length) { NoticeWindow w = _wins[_wins.Count - 1]; _wins.RemoveAt(_wins.Count - 1); w.Dispose(); }
                while (_wins.Count < all.Length) _wins.Add(new NoticeWindow());
                for (int i = 0; i < all.Length; i++) {
                    if (Dash.Visible && all[i].WorkingArea == Dash.Window.Work) { _wins[i].Hide(); continue; }   // 이 모니터에서는 대시보드 맨 위 줄이 대신한다
                    if (fresh || !_wins[i].Visible) _wins[i].Opacity = Opacity(_clock.ElapsedMilliseconds);
                    _wins[i].Place(all[i].WorkingArea);
                }
            }
#if PASTES_TEST
            internal static Func<Screen[]> TestScreens;
            internal static System.Collections.Generic.List<NoticeWindow> TestWindows { get { return _wins; } }
            internal static bool TestTimerOn { get { return _timer != null && _timer.Enabled; } }
#endif
            private static Screen[] Screens() {
#if PASTES_TEST
                if (TestScreens != null) return TestScreens();
#endif
                return Screen.AllScreens;
            }
            public static void MakeRoom() { if (_cur != null) PlaceWindows(false); }
            private static double Opacity(long now) {
                double o = Math.Min(1.0, (now - _in0) / (double)FADE_IN);
                if (_cur != null && _cur.Kind != NoticeKind.Sending && now - _hold0 > _cur.HoldMs) o = Math.Min(o, Ui.Animate ? 1.0 - (now - _hold0 - _cur.HoldMs) / (double)FADE_OUT : 0);
                return Math.Max(0, o);
            }
            // 남은 시간은 타이머가 울린 횟수가 아니라 실제로 지난 시간으로 잰다
            private static void Tick() {
                if (_cur == null) { _timer.Stop(); return; }
                long now = _clock.ElapsedMilliseconds; double o = Opacity(now);
                bool holds = _cur.Kind != NoticeKind.Sending; long left = _cur.HoldMs - (now - _hold0);
                if (holds && left <= 0 && o <= 0) { Finish(); return; }
                foreach (NoticeWindow w in _wins) if (w.Opacity != o) w.Opacity = o;
                bool fading = now - _in0 < FADE_IN || (holds && left <= 0);
                if (!fading && !holds) { _timer.Stop(); return; }
                _timer.Interval = fading ? 15 : (int)Math.Max(1, left);
                _timer.Start();
            }
            private static void Finish() {
                if (_back != null && !object.ReferenceEquals(_cur, _back)) { Display(_back); return; }
                HideAll();
            }
            private static void HideAll() {
                _cur = null;
                if (_timer != null) _timer.Stop();
                foreach (NoticeWindow w in _wins) w.Hide();
                if (_pending == null || _thumbId != _pending.Id) DropThumb();
            }
            private static void DropThumb() { if (_thumb != null) { _thumb.Dispose(); _thumb = null; } _thumbId = 0; }
            private static void Redraw() { foreach (NoticeWindow w in _wins) w.Invalidate(); }

            public static void Click(bool close) {
                if (_cur == null || _cur.Kind == NoticeKind.Sending) return;
                Finish();
                if (!close) OpenDashboard();
            }

            // 캡처를 시작하기로 정한 순간부터 그 캡처가 끝날 때까지 아무것도 띄우지 않는다
            public static void BeginCapture(int gen) {
                HotKeyForm f = HotKeyForm.Instance;
                if (f != null && f.IsHandleCreated && f.InvokeRequired) { OnUi(() => BeginCapture(gen)); return; }
                _captureGen = gen; _capturing = true;
                if (_cur != null && _cur.Kind == NoticeKind.Bad) _pending = _cur;
                HideAll();
            }
            public static void EndCapture(int gen) {
                if (gen != Volatile.Read(ref _snipGen)) return;   // 뒤이은 캡처가 진행 중
                OnUi(() => {
                    if (gen != _captureGen) return;
                    _capturing = false;
                    Notice n = _pending ?? _back; _pending = null;
                    if (n != null) Display(n);
                });
            }
        }

        internal sealed class NoticeWindow : Form {
            private const TextFormatFlags TF = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | (TextFormatFlags)0x80000;   // 0x80000: 한글 낱말 중간에서 줄을 나누지 않음
            private const int TEXT_LEFT = 68, TEXT_SIDES = 84, PADS = 24, BUTTONS = 50;   // Place와 OnPaint가 함께 쓰는 크기(100% 배율): 글의 왼쪽, 글 양옆, 위아래 여백, 단추 줄
            private Rectangle _open, _close;
            private int _hover;   // 0 없음, 1 열기, 2 닫기
            public NoticeWindow() {
                this.FormBorderStyle = FormBorderStyle.None;
                this.StartPosition = FormStartPosition.Manual;
                this.AutoScaleMode = AutoScaleMode.None;
                this.ShowInTaskbar = false;
                this.Text = "PASTES+ 알림";
                this.SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams { get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x08000088; return cp; } }   // NOACTIVATE | TOOLWINDOW | TOPMOST
            protected override void WndProc(ref Message m) {
                if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; }   // WM_MOUSEACTIVATE → MA_NOACTIVATE
                base.WndProc(ref m);
            }
            // 글 길이에 맞춰 높이를 정하고 작업 영역 아래 가운데에 놓는다
            public void Place(Rectangle wa) {
                Notice n = Notices.Current; if (n == null) return;
                int w = Math.Min(Ui.S(400), wa.Width - Ui.S(32)), tw = w - Ui.S(TEXT_SIDES);
                int h = TextRenderer.MeasureText(n.Title, Ui.F(16, true), new Size(tw, 9999), TF).Height;
                if (n.Text.Length > 0) h += Ui.S(2) + TextRenderer.MeasureText(n.Text, Ui.F(13), new Size(tw, 9999), TF).Height;
                if (n.Kind == NoticeKind.Bad) h += Ui.S(BUTTONS);
                h = Math.Max(Ui.S(68), h + Ui.S(PADS));
                this.Bounds = new Rectangle(wa.Left + (wa.Width - w) / 2, wa.Bottom - h - Ui.S(16), w, h);
                if (n.Kind == NoticeKind.Bad) { _open = new Rectangle(Ui.S(TEXT_LEFT), h - Ui.S(52), Ui.S(104), Ui.S(40)); _close = new Rectangle(_open.Right + Ui.S(8), _open.Top, Ui.S(60), Ui.S(40)); }
                else _open = _close = Rectangle.Empty;
                this.BackColor = Ui.Win; this.AccessibleName = n.Title + " " + n.Text; _hover = 0;
                if (!this.Visible) this.Show();
                Ui.StyleWindow(this);
                SetWindowPos(this.Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x13);   // TOPMOST | NOSIZE | NOMOVE | NOACTIVATE: 다른 '맨 위' 창 아래로 밀렸어도 다시 올린다
                this.Invalidate();
            }
            private int Hit(Point p) { return _open.Contains(p) ? 1 : _close.Contains(p) ? 2 : 0; }
            protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int h = Hit(e.Location); if (h != _hover) { _hover = h; Invalidate(); } }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (_hover != 0) { _hover = 0; Invalidate(); } }
            protected override void OnMouseClick(MouseEventArgs e) { base.OnMouseClick(e); if (e.Button == MouseButtons.Left) Notices.Click(Hit(e.Location) == 2); }
            protected override void OnPaint(PaintEventArgs e) {
                Notice n = Notices.Current; if (n == null) return;
                Graphics g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
                using (Pen edge = new Pen(Ui.Line)) if (Ui.HighContrast) g.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
                Rectangle slot = new Rectangle(Ui.S(12), Ui.S(12), Ui.S(44), Ui.S(44));
                if (n.Kind == NoticeKind.Got) {
                    Bitmap t = Notices.Thumb;
                    if (t != null) {
                        Rectangle r = new Rectangle(slot.X + (slot.Width - t.Width) / 2, slot.Y + (slot.Height - t.Height) / 2, t.Width, t.Height);
                        g.DrawImage(t, r);
                        using (Pen p = new Pen(Ui.Line)) g.DrawRectangle(p, r.X, r.Y, r.Width - 1, r.Height - 1);
                    }
                } else DrawIcon(g, n.Kind, new RectangleF(slot.X + Ui.S(8), slot.Y + Ui.S(8), Ui.S(28), Ui.S(28)));
                int tx = Ui.S(TEXT_LEFT), tw = Width - Ui.S(TEXT_SIDES);
                int th = TextRenderer.MeasureText(g, n.Title, Ui.F(16, true), new Size(tw, 9999), TF).Height;
                int sh = n.Text.Length > 0 ? Ui.S(2) + TextRenderer.MeasureText(g, n.Text, Ui.F(13), new Size(tw, 9999), TF).Height : 0;
                int room = Height - Ui.S(PADS) - (_open.IsEmpty ? 0 : Ui.S(BUTTONS)), y = Ui.S(12) + Math.Max(0, (room - th - sh) / 2);
                TextRenderer.DrawText(g, n.Title, Ui.F(16, true), new Rectangle(tx, y, tw, th), Ui.Text, TF);
                if (sh > 0) TextRenderer.DrawText(g, n.Text, Ui.F(13), new Rectangle(tx, y + th + Ui.S(2), tw, Height), Ui.Second, TF);
                if (!_open.IsEmpty) { DrawBtn(g, _open, "대기열 열기", Ui.Accent, Ui.AccentText, _hover == 1); DrawBtn(g, _close, "닫기", Ui.Btn, Ui.Text, _hover == 2); }
            }
            private static void DrawBtn(Graphics g, Rectangle r, string text, Color back, Color fore, bool hover) {
                using (GraphicsPath p = GetRoundedRectPath(r.X, r.Y, r.Width, r.Height, Ui.S(8)))
                using (SolidBrush b = new SolidBrush(hover ? ControlPaint.Light(back, 0.1f) : back)) g.FillPath(b, p);
                if (Ui.HighContrast) using (Pen p = new Pen(Ui.Line)) g.DrawRectangle(p, r);
                TextRenderer.DrawText(g, text, Ui.F(14, true), r, fore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            internal static void DrawIcon(Graphics g, NoticeKind kind, RectangleF r) {
                float u = r.Width / 32f;
                if (kind == NoticeKind.Sending) {
                    RectangleF c = RectangleF.Inflate(r, -2.5f * u, -2.5f * u);
                    using (Pen p = new Pen(Ui.Line, 3f * u)) g.DrawEllipse(p, c);
                    using (Pen p = new Pen(Ui.Ring, 3f * u)) { p.StartCap = p.EndCap = LineCap.Round; g.DrawArc(p, c, -90, Math.Max(20f, Notices.ProgressValue * 3.6f)); }
                    return;
                }
                Color back = kind == NoticeKind.Sent ? Ui.Ok : kind == NoticeKind.Info ? Ui.Second : Ui.Warn;
                using (SolidBrush b = new SolidBrush(back)) g.FillEllipse(b, RectangleF.Inflate(r, -2f * u, -2f * u));
                using (Pen p = new Pen(Ui.Win, 3f * u)) {
                    p.StartCap = p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                    if (kind == NoticeKind.Sent) g.DrawLines(p, new PointF[] { new PointF(r.X + 10 * u, r.Y + 16.4f * u), new PointF(r.X + 14.2f * u, r.Y + 20.6f * u), new PointF(r.X + 22.2f * u, r.Y + 12 * u) });
                    else {
                        bool info = kind == NoticeKind.Info; float x = r.X + 16 * u;
                        g.DrawLine(p, x, r.Y + (info ? 15.5f : 9) * u, x, r.Y + (info ? 23 : 17.5f) * u);
                        g.DrawLine(p, x, r.Y + (info ? 9.6f : 22.6f) * u, x, r.Y + (info ? 9.7f : 22.7f) * u);
                    }
                }
            }
        }

        // 사진 모음 알림. 글부터 띄우고 작은 그림은 준비되는 대로 채운다.
        private static int NoticeGot(int count) { return Notices.Post(NoticeKind.Got, "사진 " + count + "장 모음", GotHint(), 1500); }
        private static string GotHint() { return (Dash.KeyWorksOn(GetForegroundWindow()) ? KeyBy(DashboardKeyName()) + " 보기" : "알림을 눌러 보기") + " · 대화방에서 " + KeyBy(SendKeyName()) + " 보내기"; }

        private static void NoticeGotDib(int count, string path, byte[] dib) {   // 저장 스레드에서 부른다. 저장한 파일을 다시 읽지 않는다
            RememberPhotoSize(path, new Size(BitConverter.ToInt32(dib, 4), Math.Abs(BitConverter.ToInt32(dib, 8))));
            int id = NoticeGot(count);
            if (!NotificationsEnabled) return;
            try { using (MemoryStream ms = DibToBmpStream(dib)) using (Image img = Image.FromStream(ms)) Notices.SetThumb(id, Shrink(img, Ui.S(44), Ui.S(44))); }
            catch (Exception ex) { Log("Notice thumb: " + ex.Message); }
        }

        private static void NoticeGotFile(int count, string path) {
            int id = NoticeGot(count);
            if (!NotificationsEnabled) return;
            Task.Run(() => {
                for (int attempt = 0; attempt < 3; attempt++) {   // 보안 프로그램이 새 파일을 검사하는 동안 잠길 수 있다
                    try {
                        byte[] d;
                        using (FileStream fs = OpenShared(path)) using (MemoryStream ms = new MemoryStream()) { fs.CopyTo(ms); d = ms.ToArray(); }
                        if (!IsValidImageSignature(d)) throw new IOException("not an image yet");
                        using (MemoryStream ms = new MemoryStream(d)) using (Image img = Image.FromStream(ms)) { Notices.SetThumb(id, Shrink(img, Ui.S(44), Ui.S(44))); return; }
                    } catch (Exception ex) { if (attempt == 2) Log("Notice thumb: " + ex.Message); else Thread.Sleep(80 * (attempt + 1)); }
                }
            });
        }

        public static void PlaySound(bool isSuccess) {
            if (!SoundEnabled) return;
            try {
                string wav = Path.Combine(_appDataDir, isSuccess ? "success.wav" : "fail.wav");
                if (File.Exists(wav)) {
                    using (SoundPlayer sp = new SoundPlayer(wav)) { sp.Play(); }
                } else {
                    if (isSuccess) SystemSounds.Asterisk.Play();
                    else SystemSounds.Hand.Play();
                }
            } catch { }
        }

        #endregion

        #region 18 트레이와 메뉴
        // 역할: 트레이 아이콘, 메뉴, 훅을 다시 거는 타이머.
        // 시작점: TrayApplicationContext
        // 메뉴를 추가할 때: BuildMenu 끝의 메뉴 배열. 체크가 있으면 RefreshChecks, 저장하는 값이면 03도

        class TrayApplicationContext : ApplicationContext {
            public static TrayApplicationContext Instance;
            private NotifyIcon trayIcon;
            public HotKeyForm hookForm;
            private MenuItem menuClearAccum;
            private System.Windows.Forms.Timer _hookWatchdog;
            private System.Windows.Forms.Timer _readyDotTimer;

            public TrayApplicationContext(bool isRecovered) {
                Instance = this;
                trayIcon = new NotifyIcon();
                MainTrayIcon = trayIcon;

                menuClearAccum = new MenuItem("모두 비우기", (s, e) => {
                    ClearAccumulatedQueueWorkflow();
                });
                menuClearAccum.Enabled = false;

                SetIcon();
                trayIcon.Text = "PASTES+ " + VERSION;
                trayIcon.Visible = true;
                trayIcon.MouseClick += (s, e) => {
                    if (e.Button == MouseButtons.Left) {
                        Dash.TrayClick();
                    }
                };

                StartTimers();
                ShowStartupNotice(isRecovered);
                BuildMenu();

                hookForm = new HotKeyForm(true);
            }

            // 훅 점검(10초마다)과 보낼 준비 점 갱신(1초마다)
            private void StartTimers() {
                _hookWatchdog = new System.Windows.Forms.Timer();
                _hookWatchdog.Interval = 10000;
                int _rehookCounter = 0;
                _hookWatchdog.Tick += (s, e) => {
                    if (hookForm == null || hookForm._useRegisterHotKey) return;
                    // 훅이 없으면 바로 다시 건다
                    if (hookForm.HookHandle == IntPtr.Zero) {
                        _rehookCounter = 0;
                        Log("HookWatchdog: Hook lost! Attempting reinstall...");
                        if (hookForm.ReinstallHook()) {
                            Log("HookWatchdog: Hook reinstalled successfully.");
                        } else {
                            Log("HookWatchdog: Reinstall FAILED.");
                            ShowBalloon("단축키가 동작하지 않을 수 있습니다", "PASTES+를 다시 시작해 주세요", ToolTipIcon.Warning, 3000);
                        }
                        return;
                    }
                    // Windows는 느린 훅을 알리지 않고 없애며, 그때도 HookHandle은 그대로다. 그래서 1분마다 다시 건다
                    if (++_rehookCounter >= 6) {   // 10초 × 6
                        _rehookCounter = 0;
                        try { hookForm.ReinstallHook(); } catch { }
                    }
                };
                _hookWatchdog.Start();

                _readyDotTimer = new System.Windows.Forms.Timer();
                _readyDotTimer.Interval = 1000;
                _readyDotTimer.Tick += (s, e) => {
                    InvokeSetIcon();
                };
                _readyDotTimer.Start();
            }

            private void ShowStartupNotice(bool isRecovered) {
                string recNote = _recoveryNotice; _recoveryNotice = null;   // 대기열을 복구한 결과를 시작 안내에 합친다
                if (isRecovered) {
                    trayIcon.ShowBalloonTip(2000, "PASTES+를 다시 시작했습니다", "문제가 생겨 다시 켰습니다. 모아 둔 사진을 대시보드에서 확인하세요." + (recNote != null ? "\n" + recNote : ""), ToolTipIcon.Warning);
                    try { SystemSounds.Exclamation.Play(); } catch { }
                } else if (recNote != null) {
                    trayIcon.ShowBalloonTip(2500, "모아 둔 사진 복구", recNote, ToolTipIcon.Warning);
                } else if (_isFirstRun) {
                    Thread gt = new Thread(() => {
                        Thread.Sleep(500);
                        ShowBalloon("사용설명서를 열었습니다", "트레이 메뉴의 고급에서 다시 볼 수 있습니다", ToolTipIcon.Info, 3000);
                        ShowGuideForm();
                    });
                    gt.IsBackground = true;
                    gt.Start();
                } else if (NotificationsEnabled) {
                    trayIcon.ShowBalloonTip(1000, "PASTES+ 준비됨", "캡처 " + CaptureKeyName() + " · 전송 " + SendKeyName() + (DashHotkey != 0 ? " · 대시보드 " + DashboardKeyName() : ""), ToolTipIcon.Info);
                }
            }

            // 트레이 메뉴의 항목과 누를 때의 일. 보이는 순서는 맨 아래 두 배열이 정한다
            private void BuildMenu() {
                MenuItem menuStats = new MenuItem("통계: 기록 없음");
                menuStats.Enabled = false;
                
                MenuItem menuResetStats = new MenuItem("통계 초기화", (s, e) => {
                    TotalSuccess = 0; TotalFail = 0; TotalTimeMs = 0;
                    lock (_historyLock) { HistoryLog.Clear(); }
                    SaveSettings();
                });

                MenuItem menuHotKey = new MenuItem("설정", (s, e) => ShowOne<SettingsForm>());

                MenuItem menuHookMode = new MenuItem("비상 모드") { Checked = HookModeRegister };
                menuHookMode.Click += (s, e) => {
                    if (hookForm != null) {
                        if (hookForm._useRegisterHotKey) hookForm.SwitchToLLHook(); else hookForm.SwitchToRegisterHotKey();
                        menuHookMode.Checked = HookModeRegister;
                        if (HookModeRegister) ShowBalloon("비상 모드로 바꿨습니다", "대시보드는 트레이 아이콘을 눌러 엽니다", ToolTipIcon.Warning, 3000);
                        else ShowBalloon("표준 모드로 동작합니다", "", ToolTipIcon.Info, 2000);
                        SaveSettings();
                    }
                };

                MenuItem pTurbo = new MenuItem("고속");
                MenuItem pStd = new MenuItem("표준");
                MenuItem pCons = new MenuItem("안정");
                MenuItem menuSound = new MenuItem("소리");
                MenuItem menuNotify = new MenuItem("알림");
                MenuItem menuPause = new MenuItem("일시정지");
                MenuItem menuDoubleSpace = new MenuItem("Space 두 번으로 대시보드 열기");

                MenuItem menuAutoStart = new MenuItem("Windows를 켤 때 자동 시작");

                Action RefreshChecks = () => {
                    pTurbo.Checked = _profile == PerfProfile.Turbo;
                    pStd.Checked = _profile == PerfProfile.Standard;
                    pCons.Checked = _profile == PerfProfile.Conservative;
                    menuSound.Checked = SoundEnabled;
                    menuNotify.Checked = NotificationsEnabled;
                    menuPause.Checked = Program.IsPaused;
                    menuDoubleSpace.Checked = DoubleSpaceDashboardEnabled;
                    menuAutoStart.Checked = AutoStartEnabled;
                };
                Action RefreshChecksAndSave = () => { RefreshChecks(); SaveSettings(); };

                Action<PerfProfile> pickProfile = p => { _profile = p; _profileExplicit = true; RefreshChecksAndSave(); };
                pTurbo.Click += (s, e) => pickProfile(PerfProfile.Turbo);
                pStd.Click += (s, e) => pickProfile(PerfProfile.Standard);
                pCons.Click += (s, e) => pickProfile(PerfProfile.Conservative);
                menuSound.Click += (s, e) => { SoundEnabled = !SoundEnabled; RefreshChecksAndSave(); };
                menuNotify.Click += (s, e) => { NotificationsEnabled = !NotificationsEnabled; RefreshChecksAndSave(); };
                menuPause.Click += (s, e) => {
                    Program.IsPaused = !Program.IsPaused;
                    if (hookForm != null) hookForm.PauseChanged();
                    RefreshChecksAndSave();
                    InvokeSetIcon();
                };
                menuDoubleSpace.Click += (s, e) => {
                    DoubleSpaceDashboardEnabled = !DoubleSpaceDashboardEnabled;
                    RefreshChecksAndSave();
                };

                menuAutoStart.Click += (s, e) => ToggleAutoStart(menuAutoStart, RefreshChecks);

                MenuItem menuProfile = new MenuItem("성능");
                menuProfile.MenuItems.AddRange(new MenuItem[] { pTurbo, pStd, pCons });

                RefreshChecks(); if (_isFirstRun) SaveSettings();   // 설정을 읽지 못한 날 기본값으로 덮지 않게 시작할 때는 저장하지 않는다

                MenuItem menuLog = new MenuItem("로그", (s, e) => { try { var _pr = Process.Start("notepad.exe", _logPath); if (_pr != null) _pr.Dispose(); } catch { } });
                MenuItem menuRecent = new MenuItem("최근 알림", (s, e) => ShowHistory());
                MenuItem menuExit = new MenuItem("종료", (s, e) => ExitFromTray());

                MenuItem menuOpen = new MenuItem("대시보드 열기", (s, e) => Dash.Open(true)) { DefaultItem = true };
                MenuItem menuUndo = new MenuItem("지운 사진 되살리기", (s, e) => RestoreDeletedImage());
                MenuItem menuRecall = new MenuItem("대기열에 복원", (s, e) => RecallLastBatch());
                MenuItem menuGuide = new MenuItem("사용설명서", (s, e) => ShowGuideForm());
                MenuItem menuMore = new MenuItem("고급", new MenuItem[] { menuUndo, menuRecent, new MenuItem("-"), menuStats, menuResetStats, new MenuItem("-"), menuProfile, menuAutoStart, menuHookMode, menuDoubleSpace, new MenuItem("-"), menuGuide, menuLog });

                trayIcon.ContextMenu = new ContextMenu(new MenuItem[] { menuOpen, menuRecall, menuClearAccum, new MenuItem("-"), menuNotify, menuSound, menuPause, new MenuItem("-"), menuHotKey, menuMore, menuExit });
                trayIcon.ContextMenu.Popup += (s, e) => {   // 지금 할 수 있는 것만 누를 수 있게
                    UpdateStatsText(menuStats); menuHookMode.Checked = HookModeRegister;
                    int n = UndoableCount();
                    menuRecall.Enabled = n > 0; menuRecall.Text = n > 0 ? "대기열에 복원 (" + (_lastBatchCleared ? "비운" : "보낸") + " 사진 " + n + "장)" : "대기열에 복원";
                    menuUndo.Enabled = FirstDeletedPath() != null;
                    menuOpen.Enabled = !SendReport.Active && !_sandboxMode;
                };
            }

            private void ToggleAutoStart(MenuItem item, Action refreshChecks) {
                bool on = AutoStartEnabled = !AutoStartEnabled;
                if (!SaveSettings()) { AutoStartEnabled = !on; ShowBalloon("자동 시작을 바꾸지 못했습니다", "설정을 저장하지 못했습니다. 잠시 뒤 다시 눌러 주세요", ToolTipIcon.Warning, 3000); return; }
                refreshChecks(); item.Enabled = false;
                Task.Run(() => {   // 화면 스레드는 키보드 단축키도 맡고 있어 여기서 기다리면 안 된다
                    string bad = !on ? UnregisterStartup() : RegisterStartup() ? null : "다음에 시작할 때 다시 시도합니다. 보안 프로그램이 막았는지 확인해 주세요";
                    if (bad != null) ShowBalloon(on ? "자동 시작을 등록하지 못했습니다" : "자동 시작 등록이 남아 있습니다", bad, ToolTipIcon.Warning, 5000);
                    Dash.Post(() => item.Enabled = true);
                });
            }

            private void UpdateStatsText(MenuItem menuStats) {
                try {
                    if (trayIcon != null && trayIcon.ContextMenu != null) {
                        int total = TotalSuccess + TotalFail;
                        int rate = total > 0 ? (TotalSuccess * 100 / total) : 0;
                        double avg = TotalSuccess > 0 ? ((double)TotalTimeMs / TotalSuccess / 1000.0) : 0;
                        menuStats.Text = total == 0 ? "통계: 기록 없음" : string.Format("통계: 전송 {1}번 중 {0}번 성공({2}%), 평균 {3:F1}초", TotalSuccess, total, rate, avg);
                    }
                } catch { }
            }

            private void ExitFromTray() {
                // 단계마다 따로 감싸 하나가 실패해도 끝까지 간다. 대기열은 지우지 않고 다음 시작 때 되살린다
                try {
                    Log("Engine: user requested exit via tray menu.");
                    PrepareSafeExit();
                    try { if (hookForm != null) hookForm.Dispose(); } catch { }
                    try { trayIcon.Visible = false; } catch { }
                } catch { }
                try { Application.ExitThread(); } catch { }
                Environment.Exit(EXIT_CODE_SAFE);   // 이 코드로 끝나야 감시 프로세스가 다시 띄우지 않는다
            }

            private int QueueCount() {
                lock(_accumLock) { return _accumulatedImagePaths.Count; }
            }
            
            public void InvokeSetIcon() {
                if (hookForm != null && hookForm.IsHandleCreated) {
                    // 종료 중에는 BeginInvoke가 실패할 수 있다. 부른 작업이 자리를 돌려주지 못하고 끊기지 않게 감싼다
                    try { hookForm.BeginInvoke((Action)SetIcon); } catch (InvalidOperationException) { }
                } else SetIcon();
            }

            private const int LOOK_NORMAL = 0, LOOK_PAUSED = 1, LOOK_BUSY = 2, LOOK_SUCCESS = 3, LOOK_FULL = 4;   // _trayArt의 칸 번호
            private static Bitmap _trayArt;   // 64px 그림 다섯 칸
            // 64px로 그린 뒤 실제 트레이 크기로 줄인다. Windows가 줄이면 거칠게 나온다. dot: -1 없음, 0 대상 아님, 1 보낼 준비됨
            internal static Bitmap DrawTray(int look, int count, bool failed, int dot, int size) {
                if (_trayArt == null) using (Stream st = typeof(Program).Assembly.GetManifestResourceStream("tray.png")) if (st != null) using (Image m = Image.FromStream(st)) _trayArt = new Bitmap(m);
                Bitmap small = new Bitmap(size, size);
                using (Bitmap big = new Bitmap(64, 64)) {
                    using (Graphics g = Graphics.FromImage(big)) {
                        g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        if (_trayArt == null) g.Clear(Color.Gold); else g.DrawImage(_trayArt, new Rectangle(0, 0, 64, 64), new Rectangle(look * 64, 0, 64, 64), GraphicsUnit.Pixel);
                        Color red = Color.FromArgb(235, 45, 40);
                        if (count > 0) {
                            string text = count > 99 ? "99+" : count.ToString();
                            RectangleF r = text.Length > 1 ? new RectangleF(18, 28, 45, 35) : new RectangleF(28, 28, 35, 35);
                            using (GraphicsPath p = new GraphicsPath()) using (SolidBrush b = new SolidBrush(look == LOOK_FULL ? Color.FromArgb(14, 20, 54) : red)) {
                                p.AddArc(r.X, r.Y, r.Height, r.Height, 90, 180); p.AddArc(r.Right - r.Height, r.Y, r.Height, r.Height, 270, 180); p.CloseFigure(); g.FillPath(b, p);
                            }
                            using (Font f = new Font(HotKeyForm.KoreanFamily, text.Length > 2 ? 21 : 29, FontStyle.Bold, GraphicsUnit.Pixel)) using (SolidBrush b = new SolidBrush(Color.White)) using (GraphicsPath p = new GraphicsPath()) {
                                p.AddString(text, f.FontFamily, (int)FontStyle.Bold, f.Size, PointF.Empty, StringFormat.GenericTypographic);
                                RectangleF t = p.GetBounds(); g.TranslateTransform(r.X + r.Width / 2 - t.X - t.Width / 2, r.Y + r.Height / 2 - t.Y - t.Height / 2); g.FillPath(b, p); g.ResetTransform();
                            }
                        }
                        if (failed) {   // 놓친 실패
                            using (SolidBrush b = new SolidBrush(Color.FromArgb(230, 90, 0))) g.FillEllipse(b, 1f, 1f, 30f, 30f);
                            using (Pen p = new Pen(Color.White, 5f)) { p.StartCap = p.EndCap = LineCap.Round; g.DrawLine(p, 16f, 8f, 16f, 16f); g.DrawLine(p, 16f, 23.5f, 16f, 24f); }
                        }
                        if (dot >= 0) {
                            using (SolidBrush b = new SolidBrush(Color.White)) g.FillEllipse(b, 42f, 1f, 21f, 21f);
                            using (SolidBrush b = new SolidBrush(dot == 1 ? Color.FromArgb(20, 170, 70) : Color.FromArgb(130, 130, 130))) g.FillEllipse(b, 45f, 4f, 15f, 15f);
                        }
                    }
                    using (Graphics g = Graphics.FromImage(small)) using (ImageAttributes ia = new ImageAttributes()) {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality; ia.SetWrapMode(WrapMode.TileFlipXY);
                        g.DrawImage(big, new Rectangle(0, 0, size, size), 0, 0, 64, 64, GraphicsUnit.Pixel, ia);
                    }
                }
                return small;
            }

            private void SetIcon() {
                try {
                    int shown = QueueCount();
                    int look = Program.IsPaused ? LOOK_PAUSED : _successFlashActive ? LOOK_SUCCESS : IsWorkflowRunning ? LOOK_BUSY : shown >= MAX_QUEUE ? LOOK_FULL : LOOK_NORMAL;
                    int dot = shown > 0 && !IsWorkflowRunning ? (IsTargetWindowActiveForReadyDot() ? 1 : 0) : -1;
                    using (Bitmap bmp = DrawTray(look, shown, Notices.LastFailure != null, dot, SystemInformation.SmallIconSize.Width)) ReplaceTrayIcon(bmp);
                    UpdateTrayText(QueueCount());
                } catch (Exception ex) {
                    // 두 모니터에서 캡처한 직후 아이콘을 그리다 실패할 수 있다. 다음 작업 때 다시 그린다
                    try { Log("SetIcon absorbed: " + ex.Message); } catch { }
                }
            }

            private void ReplaceTrayIcon(Bitmap bmp) {
                Icon oldIcon = trayIcon.Icon;   // 예전 아이콘은 직접 없애야 한다
                IntPtr hIcon = bmp.GetHicon();
                try {
                    using (Icon tmpIcon = Icon.FromHandle(hIcon)) {
                        trayIcon.Icon = (Icon)tmpIcon.Clone();
                    }
                } finally {
                    DestroyIcon(hIcon);
                }
                if (oldIcon != null) { try { oldIcon.Dispose(); } catch { } }
            }

            // 아이콘에 대면 나오는 글과 [모두 비우기]의 장수
            private void UpdateTrayText(int count) {
                trayIcon.Text = count > 0 ? string.Format("PASTES+ {0}\n사진 {1}장 대기 중", VERSION, count) : "PASTES+ " + VERSION;
                if (menuClearAccum != null) {
                    menuClearAccum.Text = count > 0 ? "모두 비우기 (" + count + "장)" : "모두 비우기";
                    menuClearAccum.Enabled = count > 0;
                }
            }

            private bool IsTargetWindowActiveForReadyDot() {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                StringBuilder c = new StringBuilder(256), t = new StringBuilder(256);
                GetClassName(fg, c, 256); GetWindowText(fg, t, 256);
                return IsKakaoWindow(GetWindowProcessName(fg), c.ToString()) || IsPhoneLinkWindow(c.ToString(), t.ToString());
            }

            protected override void Dispose(bool disposing) {
                if (disposing && trayIcon != null) { trayIcon.Visible = false; trayIcon.Dispose(); }
                if (disposing && hookForm != null) { hookForm.Dispose(); }
                if (disposing && _hookWatchdog != null) { try { _hookWatchdog.Stop(); _hookWatchdog.Dispose(); } catch { } _hookWatchdog = null; }
                if (disposing && _readyDotTimer != null) { try { _readyDotTimer.Stop(); _readyDotTimer.Dispose(); } catch { } _readyDotTimer = null; }
                base.Dispose(disposing);
            }
        }

        // 어느 스레드에서나 부른다. 트레이가 아직 없으면 아무 일도 하지 않는다
        private static void RefreshTray() { if (TrayApplicationContext.Instance != null) TrayApplicationContext.Instance.InvokeSetIcon(); }

        // 전송에 성공하면 트레이 아이콘을 1.5초 동안 성공 모양으로 바꾼다
        public static void TriggerSuccessFlash() {
            _successFlashActive = true;
            if (TrayApplicationContext.Instance != null) {
                if (HotKeyForm.Instance != null && HotKeyForm.Instance.InvokeRequired) {
                    HotKeyForm.Instance.BeginInvoke((Action)TrayApplicationContext.Instance.InvokeSetIcon);
                } else {
                    TrayApplicationContext.Instance.InvokeSetIcon();
                }
            }

            Action startTimer = () => {
                if (_successFlashTimer == null) {
                    _successFlashTimer = new System.Windows.Forms.Timer();
                    _successFlashTimer.Interval = 1500;
                    _successFlashTimer.Tick += (s, e) => {
                        _successFlashActive = false;
                        _successFlashTimer.Stop();
                        RefreshTray();
                    };
                }
                _successFlashTimer.Stop();
                _successFlashTimer.Start();
            };

            if (HotKeyForm.Instance != null && HotKeyForm.Instance.InvokeRequired) {
                HotKeyForm.Instance.BeginInvoke(startTimer);
            } else {
                startTimer();
            }
        }

        #endregion

        #region 19 대시보드
        // 역할: 대기열을 보고 고치는 창.
        // 시작점: Dash(여닫기), DashboardForm(화면), DashLayout(크기 계산)
        // 단추를 추가할 때: DashboardForm의 필드, 생성자(컨트롤 등록과 클릭 연결), PlaceButtons, 선택에 따른 Dim(PickAt). 키로도 쓰면 ProcessCmdKey와 22도
        // 주의: 그리는 동안 파일을 읽지 않는다. 고른 사진은 IsPicked로만 판정한다(그리기, 삭제, 메뉴가 같은 답을 쓰게).

        // 대시보드 여닫기. 훅은 판정과 키 삼키기만 하고 실제 여닫기는 여기서(UI 스레드) 한다
        internal static class Dash {
            public static volatile DashboardForm Window;   // null이 아니면 화면에 보이는 상태
            private static IntPtr _prev;       // 열기 직전의 앞 창(닫으면 돌아갈 곳)
            private static IntPtr _baseline;   // 활성화에 실패했을 때 앞에 있어도 되는 창
            private static bool _wasActive;
            private static int _outsideAt;     // 바깥을 눌러 닫힌 때
            private static System.Windows.Forms.Timer _watch;
            private static readonly IntPtr TOPMOST = (IntPtr)(-1);

            public static bool Visible { get { return Window != null; } }

            // F1을 받는 앞 창: 브라우저 세 가지, 카카오톡, 휴대폰 연결, 바탕화면
            public static bool KeyAllowed(string proc, string cls, string title) {
                if (cls == "" || cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd") return true;
                foreach (string b in new string[] { "chrome", "msedge", "whale" }) if (string.Equals(proc, b, StringComparison.OrdinalIgnoreCase)) return true;
                return IsKakaoWindow(proc, cls) || IsPhoneLinkWindow(cls, title);
            }
            public static bool KeyWorksOn(IntPtr fg) {
                if (DashHotkey == 0 || (HotKeyForm.Instance != null && HotKeyForm.Instance._useRegisterHotKey)) return false;
                if (fg == IntPtr.Zero) return true;
                string cls = WindowClass(fg), title = WindowTitle(fg);
                return KeyAllowed(GetWindowProcessName(fg), cls, title);
            }
            public static bool IsOwn(IntPtr h) { if (h == IntPtr.Zero) return false; uint pid; GetWindowThreadProcessId(h, out pid); return pid == (uint)_ownPid; }
            private static readonly int _ownPid = Process.GetCurrentProcess().Id;

            public static void Post(Action a) { HotKeyForm f = HotKeyForm.Instance; if (f != null && f.IsHandleCreated) f.BeginInvoke(a); }
            public static void Toggle() { if (Visible) Close(true); else Open(); }
            // 트레이를 누르면 그 순간 대시보드가 먼저 닫힌다. 그 닫힘이 이번 누름 때문이면 다시 열지 않는다
            public static void TrayClick() { if (!Visible && _outsideAt != 0 && unchecked((uint)(Environment.TickCount - _outsideAt)) < 500) { _outsideAt = 0; return; } if (Visible) Close(true); else Open(true); }

            public static void Open() { Open(false); }
            // atCursor = 마우스가 있는 모니터에 연다(트레이와 알림). 아니면 앞 창이 있는 모니터에 연다
            public static void Open(bool atCursor) {
                if (Visible || SendReport.Active || _sandboxMode) return;   // 보내는 중에 열면 대화방에서 입력을 빼앗아 전송이 끊긴다
                IntPtr fg = GetForegroundWindow();
                string cls = WindowClass(fg);
                _baseline = fg; _wasActive = false;
                _prev = cls == "Shell_TrayWnd" || IsOwn(fg) ? IntPtr.Zero : fg;
                string caption = WindowTitle(fg);   // 이름을 title로 하지 않는다. 시험 빌드가 IsPhoneLinkWindow(cls, title)이라는 글자를 찾아 바꾼다
                bool chat = IsKakaoWindow(GetWindowProcessName(fg), cls) || IsPhoneLinkWindow(cls, caption);
                Ui.Refresh(); PreparePhotoSizes();
                Rectangle wa = (atCursor || _prev == IntPtr.Zero ? Screen.FromPoint(Cursor.Position) : Screen.FromHandle(_prev)).WorkingArea;
                if (wa.Width < 640) wa = Screen.PrimaryScreen.WorkingArea;   // 그 사이 앞 창이 닫히면 빈 크기가 온다
                DashboardForm w = new DashboardForm(wa, chat);
                Window = w;
                w.Deactivate += (s, e) => Post(() => { if (Window == w) Check(); });
                w.FormClosed += (s, e) => { if (Window == w) Window = null; };
                Ui.StyleWindow(w); w.StartOpen(); w.Show(); Notices.WatchDisplay(); Notices.MakeRoom();
                SetWindowPos(w.Handle, TOPMOST, 0, 0, 0, 0, 0x13);
                // 방금 입력한 프로그램이어야 Windows가 앞으로 나오는 것을 허용한다. 그래서 움직임 없는 마우스 입력을 한 번 보낸다(시험 100번 모두 성공)
                SendInputs(new INPUT[] { new INPUT { type = 0, U = new InputUnion { mi = new MOUSEINPUT { dwFlags = 1 } } } });
                SetForegroundWindow(w.Handle);
                GetAsyncKeyState(1); GetAsyncKeyState(2);   // 열기 전에 눌렀던 기록을 비운다
                if (GetForegroundWindow() == w.Handle) _wasActive = true; else Log("Dashboard shown but not activated.");
                if (_watch == null) { _watch = new System.Windows.Forms.Timer { Interval = 60 }; _watch.Tick += (s, e) => Check(); }
                if (!_wasActive) _watch.Start();
            }

            // 앞 창이 아닌 동안에만 확인한다. 전역 마우스 훅은 쓰지 않는다
            private static void Check() {
                DashboardForm w = Window;
                if (w == null) { if (_watch != null) _watch.Stop(); return; }
                IntPtr fg = GetForegroundWindow();
                if (fg == w.Handle) { _wasActive = true; _watch.Stop(); return; }
                bool click = ((GetAsyncKeyState(1) | GetAsyncKeyState(2)) & 0x8001) != 0;
                if (IsOwn(fg)) { _watch.Start(); return; }   // 크게 보기·메뉴·설명서·설정으로 옮겨 간 것
                bool moved = fg != IntPtr.Zero && (_wasActive || fg != _baseline);
                if (moved || (click && !IsOwn(WindowFromPoint(Cursor.Position)))) { _outsideAt = Environment.TickCount; Close(false); return; }
                _watch.Start();
            }

            // back: F1·Esc·F4·F3으로 닫을 때 원래 창으로 돌아간다. 바깥을 눌렀으면 누른 창을 그대로 둔다
            public static void Close(bool back) {
                DashboardForm w = Window;
                if (w == null) return;
                Window = null;
                if (_watch != null) _watch.Stop();
                IntPtr fg = GetForegroundWindow();
                if (back && _prev != IntPtr.Zero && IsOwn(fg)) SetForegroundWindow(_prev);   // 아직 앞 창일 때 불러야 Windows가 받아 준다
                foreach (Form f in new System.Collections.ArrayList(Application.OpenForms)) if (f is LightboxForm) f.Hide();   // 크게 보기도 함께(캡처에 찍히지 않게)
                w.Hide();
                Post(() => { try { w.Close(); w.Dispose(); } catch { } });
            }
            public static void Reload() { if (Visible) Post(() => { DashboardForm w = Window; if (w != null) w.Reload(); }); }
        }

        internal static void OpenDashboard() { Dash.Open(true); }

        public static void RefreshDashboard() { try { Dash.Reload(); } catch { } }

        // 저장 중 이름(확장자 없음)과 완료 이름을 같은 사진으로 본다
        internal static string PhotoKey(string path) { return Path.ChangeExtension(path, null); }
        internal static void RememberPhotoSize(string path, Size size) { lock (_photoSizes) { if (_photoSizes.Count >= 200) _photoSizes.Clear(); _photoSizes[PhotoKey(path)] = size; } }   // 비워도 대시보드가 열 때 파일에서 다시 읽는다
        internal static Size KnownPhotoSize(string key) { Size s; lock (_photoSizes) return _photoSizes.TryGetValue(key, out s) ? s : Size.Empty; }

        // 모르는 크기는 다른 스레드에서 파일 머리만 읽고 최대 0.1초 기다린다. 늦으면 임시 모양으로 열고 나중에 맞춘다
        internal static void PreparePhotoSizes() {
            System.Collections.Generic.List<string> need = new System.Collections.Generic.List<string>(), keys = new System.Collections.Generic.List<string>();
            lock (_accumLock) foreach (string p in _accumulatedImagePaths) { keys.Add(PhotoKey(p)); if (!IsSavingPath(p) && KnownPhotoSize(PhotoKey(p)).IsEmpty) need.Add(p); }
            lock (_photoSizes) foreach (string k in new System.Collections.Generic.List<string>(_photoSizes.Keys)) if (!keys.Contains(k)) _photoSizes.Remove(k);
            if (need.Count == 0) return;
            Task.Run(() => {
                foreach (string p in need) try { using (FileStream fs = OpenShared(p)) using (Image img = Image.FromStream(fs, false, false)) RememberPhotoSize(p, img.Size); } catch { }
            }).Wait(100);
        }

        // 대시보드: 보내기 전 확인·삭제·순서·되돌리기. 적으면 한 줄, 많으면 슬라이드
        internal sealed class DashLayout {
            // 계산, 배치, 그리기가 함께 쓰는 크기(100% 배율). 배율을 곱해 반올림하므로 STRIP_STEP을 폭과 틈으로 나눠 곱하면 1px 어긋난다
            public const int PAD = 16, GAP = 12, TIP = 48, FOOT = 68;                         // 여백, 사진 사이, 맨 위 안내 줄, 맨 아래 단추 줄
            public const int STRIP_W = 48, STRIP_H = 40, STRIP_GAP = 4, STRIP_STEP = 52;     // 작은 사진 줄
            public bool Slide;
            public int Ph, Total, Width, Body;   // 사진 높이, 사진 줄 전체 너비, 창 너비, 사진 영역 높이
            public int[] W;                      // 사진별 자리 너비
            // 자리의 가로세로 비율. 지나치게 길거나 넓은 사진은 자리만 줄이고 안에서 맞춰 그린다
            public static double Aspect(Size z) { return Math.Min(3.0, Math.Max(0.4, z.Height > 0 ? (double)z.Width / z.Height : 1.0)); }
            // 화면을 만지지 않는 계산만 한다. 시안 E안과 같은 식. fixedW > 0이면 창 너비를 그대로 둔다(지우는 동안 단추가 제자리에 있게)
            public static DashLayout Fit(Size[] photos, Size work, float scale, int fixedW, bool tip) {
                Func<double, int> s = px => (int)Math.Round(px * scale);
                int n = photos.Length, pad = s(PAD), gap = s(GAP), maxW = Math.Min(s(944), work.Width - s(32));
                double[] box = new double[n]; double sum = 0; int natural = 0;
                for (int i = 0; i < n; i++) {
                    box[i] = Aspect(photos[i]);
                    sum += box[i]; natural = Math.Max(natural, photos[i].Height);
                }
                DashLayout l = new DashLayout { W = new int[n] };
                int inner = (fixedW > 0 ? fixedW : maxW) - pad * 2;
                int one = n > 0 ? (int)Math.Floor((inner - gap * (n - 1)) / sum) : 0;
                l.Slide = n > 1 && one < s(140);
                int chrome = pad * 2 + (n > 1 ? s(28) : 0) + (l.Slide ? s(STRIP_STEP) : 0);
                int ph = l.Slide ? s(236) : Math.Min(one, s(n == 1 ? 350 : 300));
                if (!l.Slide && natural > 0) ph = Math.Min(ph, Math.Max(s(140), natural));   // 작은 사진 때문에 빈 자리만 커지지 않게
                l.Ph = Math.Max(s(60), Math.Min(ph, work.Height - s(32) - s(FOOT) - (tip ? s(TIP) : 0) - chrome));
                for (int i = 0; i < n; i++) { l.W[i] = (int)Math.Floor(box[i] * l.Ph); l.Total += l.W[i]; }
                l.Total += gap * Math.Max(0, n - 1);
                l.Width = fixedW > 0 ? fixedW : l.Slide ? maxW : Math.Min(maxW, Math.Max(s(n > 1 ? 640 : 400), l.Total + pad * 2));
                l.Body = n == 0 ? s(120) : l.Ph + chrome;
                return l;
            }
        }

        internal sealed class DashboardForm : Form {
            private sealed class Item { public string Key, Path; public Size Size; public Bitmap Big, Small; public int BigH, Tries; public bool Missing, Failed; public bool Saving { get { return IsSavingPath(Path); } } }
            private sealed class PhotoArea : Control {
                public PhotoArea() { SetStyle(ControlStyles.Selectable | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, true); TabStop = true; AccessibleRole = AccessibleRole.List; }
            }
            private enum Tip { Auto, Cut, Cleared, Said }   // Auto = 놓친 실패나 직전 묶음

            private System.Collections.Generic.List<Item> _items = new System.Collections.Generic.List<Item>();
            private int _sel;   // 가운데에 두고 보는 사진. 화살표와 Space의 기준
            // 직접 고른 사진의 Key. 비었으면 _sel 한 장을 고른 것으로 본다. 열 때나 지운 뒤 저절로 잡힌 사진은 넣지 않는다(Ctrl+클릭에 딸려 지워지지 않게)
            private readonly System.Collections.Generic.HashSet<string> _picked = new System.Collections.Generic.HashSet<string>();
            private int _cut, _cutSaving;   // 방금 지운 수와 그 가운데 되돌릴 수 없는 수
            private Rectangle _work; private readonly bool _onChat;
            private DashLayout _l; private int _fixedW, _maxN; private bool _tipShown;
            private Tip _tip; private string _said = "", _saidMore = "";
            private Rectangle[] _cells = new Rectangle[0], _strip = new Rectangle[0];   // 그리기·누르기·끌기가 함께 쓰는 사진별 위치(밀기 전)
            private Rectangle _stripClip;
            private float _x, _x0, _x1, _sx, _sx0, _sx1;   // 사진 줄과 작은 줄의 밀린 거리: 지금, 시작, 목표
            private long _slide0 = -1, _open0 = -1;
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private readonly System.Windows.Forms.Timer _anim = new System.Windows.Forms.Timer { Interval = 15 }, _second = new System.Windows.Forms.Timer { Interval = 1000 };
            private readonly PhotoArea _area = new PhotoArea();
            private readonly DashButton _back = new DashButton("한 칸 앞", null), _fwd = new DashButton("한 칸 뒤", null), _del = new DashButton("삭제", "선택한 사진 삭제") { Red = true }, _clear = new DashButton("모두 비우기", null) { Ghost = true },
                _help = new DashButton("", "사용설명서") { Ghost = true, Glyph = 3 }, _prev = new DashButton("", "이전 사진") { Ghost = true, Glyph = 1 }, _next = new DashButton("", "다음 사진") { Ghost = true, Glyph = 2 }, _tipBtn = new DashButton("", null);
            private Action _tipDo; private string _tipText = "", _tipMore = ""; private bool _tipWarn;
            private bool _loading; private ContextMenuStrip _menu;
            private Point _downAt; private string _dragKey; private bool _dragging, _dragStrip; private int _dropAt = -1;
            private string _xKey; private int _hotX = -1;                                       // 누른 X 단추, 마우스가 올라간 X 단추
            private bool _bandDown, _banding; private Keys _bandMods; private Point _bandAt;   // 여러 장 고르기: 누름, 끄는 중, 함께 누른 키, 지금 자리
            private bool _canEnlarge;

            public DashboardForm(Rectangle work, bool onChat) {
                _work = work; _onChat = onChat;
                SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
                AutoScaleMode = AutoScaleMode.None; FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; ShowInTaskbar = false; KeyPreview = true;
                Text = "PASTES+ 대기열"; BackColor = Ui.Win; _area.BackColor = Ui.Body;
                foreach (Control c in new Control[] { _area, _back, _fwd, _del, _clear, _help, _tipBtn }) { c.TabIndex = Controls.Count; Controls.Add(c); }
                _area.Controls.Add(_prev); _area.Controls.Add(_next);
                On(_back, () => Shift(-1)); On(_fwd, () => Shift(1)); On(_del, Delete); On(_clear, ClearAll); On(_help, ShowGuideForm); On(_prev, () => Look(-1)); On(_next, () => Look(1)); On(_tipBtn, () => { if (_tipDo != null) _tipDo(); });
                _area.Paint += (s, e) => PaintPhotos(e.Graphics);
                _area.MouseDown += AreaDown; _area.MouseMove += AreaMove; _area.MouseUp += AreaUp;
                _area.MouseCaptureChanged += (s, e) => { if (!_area.Capture) CancelDrag(); };
                _area.MouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left && _canEnlarge && Hit(e.Location) >= 0) Enlarge(); };
                _area.MouseLeave += (s, e) => HotX(-1);
                _anim.Tick += (s, e) => Animate(); _second.Tick += (s, e) => { if (_tip == Tip.Auto || _tip == Tip.Cleared) Relayout(); };
                Reload(); PickAt(_items.Count - 1, false); _second.Start();   // 가장 최근 사진부터
                if (Ui.Animate) { _open0 = 0; Opacity = 0; _anim.Start(); }
            }
            // 마우스로 눌렀으면 초점을 사진으로 돌려 화살표·Delete가 바로 듣게 한다. 키보드로 눌렀으면 단추에 둔다
            private void On(DashButton b, Action a) { b.Click += (s, e) => { if (!b.Dim) a(); if (e is MouseEventArgs || !b.Visible) _area.Focus(); }; }

            protected override bool ShowWithoutActivation { get { return true; } }   // 앞으로 부르는 일은 Dash.Open이 한다
            protected override CreateParams CreateParams { get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x88; return cp; } }   // TOOLWINDOW | TOPMOST
            public Rectangle Work { get { return _work; } }
            public void ScreenChanged() { Rectangle wa = Screen.FromControl(this).WorkingArea; if (wa == _work || wa.Width < 640) return; _work = wa; _fixedW = 0; Relayout(); }

            // ---------- 목록과 배치 ----------
            public void Reload(string select = null, bool refit = false) {
                CancelDrag(); _hotX = -1;   // 사진의 번호가 달라진다
                System.Collections.Generic.List<string> paths; lock (_accumLock) paths = new System.Collections.Generic.List<string>(_accumulatedImagePaths);
                string keep = select != null ? PhotoKey(select) : _sel >= 0 && _sel < _items.Count ? _items[_sel].Key : null;
                System.Collections.Generic.List<Item> old = _items, now = new System.Collections.Generic.List<Item>();
                foreach (string p in paths) {
                    string key = PhotoKey(p); Item it = old.Find(x => x.Key == key);
                    if (it != null) old.Remove(it); else it = new Item { Key = key };
                    it.Path = p; if (it.Size.IsEmpty) it.Size = KnownPhotoSize(key);
                    now.Add(it);
                }
                int oldSel = _sel; foreach (Item it in old) Free(it);
                _items = now;
                int at = keep == null ? -1 : now.FindIndex(x => x.Key == keep);
                _sel = at >= 0 ? at : Math.Max(0, Math.Min(oldSel, now.Count - 1));   // 지워졌으면 다음 사진, 마지막이었으면 이전 사진
                if (select != null) _picked.Clear(); else _picked.RemoveWhere(k => !now.Exists(x => x.Key == k));
                if (_picked.Count == 1) _sel = now.FindIndex(IsPicked);
                if (now.Count > _maxN || refit) { _fixedW = 0; _maxN = now.Count; }
                Relayout();
            }
            private void Relayout() {
                ReadTip();
                Size[] sizes = new Size[_items.Count];
                for (int i = 0; i < sizes.Length; i++) sizes[i] = _items[i].Size.IsEmpty ? new Size(600, 400) : _items[i].Size;
                bool tip = _tipText.Length > 0;
                _l = DashLayout.Fit(sizes, _work.Size, Ui.Scale, _fixedW, tip); _fixedW = _l.Width; _tipShown = tip;
                if (_dragStrip && !_l.Slide) CancelDrag();
                int top = tip ? Ui.S(DashLayout.TIP) : 0, w = _l.Width, h = top + _l.Body + Ui.S(DashLayout.FOOT);
                Rectangle b = new Rectangle(_work.Left + (_work.Width - w) / 2, _work.Bottom - h - Ui.S(16) + Lift(), w, h);
                bool resized = b.Size != Size;
                if (b != Bounds) Bounds = b;
                _area.Bounds = new Rectangle(0, top, w, _l.Body);
                PlacePhotos();
                PlaceButtons(top + _l.Body + Ui.S(14));
                if (ActiveControl != null && !ActiveControl.Visible) _area.Focus();
                if (resized && IsHandleCreated) Ui.StyleWindow(this);
                PickAt(_sel, false);
                LoadNextPreview();
            }
            // 큰 사진과 작은 사진의 자리, 작은 사진 줄 양옆의 단추
            private void PlacePhotos() {
                int n = _items.Count, w = _l.Width, pad = Ui.S(DashLayout.PAD), gap = Ui.S(DashLayout.GAP), step = Ui.S(DashLayout.STRIP_STEP), sh = Ui.S(DashLayout.STRIP_H);
                _cells = new Rectangle[n]; int x = 0;
                for (int i = 0; i < n; i++) { _cells[i] = new Rectangle(x, pad, _l.W[i], _l.Ph); x += _l.W[i] + gap; }
                int sw = Math.Min(w - pad * 2 - Ui.S(96), StripWidth(n)), sy = _l.Body - pad - sh;
                _stripClip = new Rectangle((w - sw) / 2, sy, sw, sh);
                _strip = new Rectangle[_l.Slide ? n : 0];
                for (int i = 0; i < _strip.Length; i++) _strip[i] = new Rectangle(i * step, sy, Ui.S(DashLayout.STRIP_W), sh);
                _prev.Bounds = new Rectangle(_stripClip.Left - Ui.S(48), sy, Ui.S(40), Ui.S(40)); _next.Bounds = new Rectangle(_stripClip.Right + Ui.S(8), sy, Ui.S(40), Ui.S(40));
                _prev.Visible = _next.Visible = _l.Slide;
            }
            private static int StripWidth(int n) { return n * Ui.S(DashLayout.STRIP_STEP) - Ui.S(DashLayout.STRIP_GAP); }
            // 맨 아래 단추는 오른쪽부터 놓는다. 좁으면 삭제와 도움말만 둔다
            private void PlaceButtons(int y) {
                int n = _items.Count, w = _l.Width, r = w - Ui.S(12), bh = Ui.S(40); bool many = n > 1, wide = w >= Ui.S(640);
                Put(_help, true, ref r, Ui.S(40), y, bh, 0);
                if (wide) Put(_clear, many, ref r, Ui.S(104), y, bh, 0);
                else _clear.Visible = false;
                if (wide) r -= Ui.S(25);
                Put(_del, n > 0, ref r, Ui.S(56), y, bh, 0);
                if (wide) { Put(_fwd, many, ref r, Ui.S(80), y, bh, Ui.S(8)); Put(_back, many, ref r, Ui.S(80), y, bh, Ui.S(4)); } else _fwd.Visible = _back.Visible = false;
                _textRight = r - Ui.S(8); _sepX = _del.Right + Ui.S(12);
                bool act = _tipShown && _tipDo != null; _tipBtn.Visible = act;   // 창을 띄우기 전에는 Visible이 늘 false로 읽힌다
                if (act) { int bw = TextRenderer.MeasureText(_tipBtn.Text, Ui.F(14, true)).Width + Ui.S(20); _tipBtn.Bounds = new Rectangle(w - Ui.S(8) - bw, Ui.S(8), bw, Ui.S(32)); }
            }
            private int _textRight, _sepX;
            private string StatusLine() { int n = _items.Count, saving = _items.FindAll(i => i.Saving).Count; return n == 0 ? "대기열이 비었습니다" : "사진 " + n + "장" + (_picked.Count > 1 ? " · " + _picked.Count + "장 선택" : "") + (saving > 0 ? " · 저장 중 " + saving + "장" : ""); }
            private string StatusSub() { int n = _items.Count; string send = SendKeyName(); return n == 0 ? KeyBy(CaptureKeyName()) + " 화면을 캡처하세요" : !_onChat ? "대화방에서 " + KeyBy(send) + " 보내기" : KeyBy(send) + " 닫기 · " + (n < CONFIRM_COUNT ? "한 번 더 누르면 전송" : "대화방에서 " + send + " 두 번"); }
            private static void Put(Control c, bool show, ref int right, int w, int y, int h, int gap) { right -= gap + w; c.Bounds = new Rectangle(right, y, w, h); c.Visible = show; }

            private void PickAt(int i, bool animate) {
                int n = _items.Count; _sel = Math.Max(0, Math.Min(n - 1, i));
                bool many = _picked.Count > 1;
                _prev.Dim = _sel <= 0; _next.Dim = _sel >= n - 1; _back.Dim = many || _prev.Dim; _fwd.Dim = many || _next.Dim;   // 순서는 한 장씩만 옮긴다
                _del.AccessibleName = many ? "선택한 사진 " + _picked.Count + "장 삭제" : "선택한 사진 삭제";
                int w = _l.Width, pad = Ui.S(DashLayout.PAD);
                _x1 = !_l.Slide ? (w - _l.Total) / 2 : Math.Min(pad, Math.Max(w - pad - _l.Total, w / 2 - _cells[_sel].Left - _cells[_sel].Width / 2));
                int full = StripWidth(n);
                _sx1 = _stripClip.Left + (_l.Slide ? Math.Min(0, Math.Max(_stripClip.Width - full, _stripClip.Width / 2 - _strip[_sel].Left - Ui.S(DashLayout.STRIP_W / 2))) : 0);
                if (animate && Ui.Animate && (_x1 != _x || _sx1 != _sx)) { _x0 = _x; _sx0 = _sx; _slide0 = _clock.ElapsedMilliseconds; _anim.Start(); }   // 도중이면 지금 자리에서 새 목표로
                else { _x = _x1; _sx = _sx1; _slide0 = -1; }
                _area.AccessibleDescription = (_tipText.Length > 0 ? _tipText + ". " + _tipMore + ". " : "") + StatusLine() + ". " + StatusSub();
                _area.AccessibleName = n == 0 ? "대기열이 비었습니다" : "보낼 사진 " + n + "장 중 " + (many ? _picked.Count + "장 선택" : (_sel + 1) + "번째 선택");
                Invalidate(true);
            }
            private void Step(int d) { if (_items.Count > 0) Choose(_sel + d); }

            // ---------- 고르기: 바꾼 뒤에는 반드시 PickAt까지 간다(상태 글, 단추, 접근성 이름) ----------
            private bool IsPicked(Item it) { return _picked.Count > 0 ? _picked.Contains(it.Key) : it == Cur; }
            private void Choose(int i) { i = Math.Max(0, Math.Min(_items.Count - 1, i)); _picked.Clear(); _picked.Add(_items[i].Key); PickAt(i, true); LoadNextPreview(); }
            // 휠과 ‹ ›. 여러 장을 골라 둔 채 옆을 볼 수 있게 고른 것을 지우지 않는다
            private void Look(int d) { if (_items.Count == 0) return; if (_picked.Count < 2) { Choose(_sel + d); return; } PickAt(_sel + d, true); LoadNextPreview(); }
            private void PickMany(System.Collections.Generic.IEnumerable<string> keys) {
                System.Collections.Generic.List<string> next = new System.Collections.Generic.List<string>(keys);   // _picked에서 만든 목록일 수 있어 먼저 옮겨 담는다
                _picked.Clear(); foreach (string k in next) _picked.Add(k);
                if (_items.Count == 0) return;
                int near = _sel;   // 보던 사진이 빠졌으면 고른 것 가운데 가장 가까운 사진으로
                for (int d = 0; d < _items.Count; d++) {
                    if (_sel - d >= 0 && IsPicked(_items[_sel - d])) { near = _sel - d; break; }
                    if (_sel + d < _items.Count && IsPicked(_items[_sel + d])) { near = _sel + d; break; }
                }
                PickAt(near, true); LoadNextPreview();
            }
            // Ctrl+클릭은 한 장을 더하거나 빼고, Shift+클릭은 보던 사진부터 누른 사진까지 고른다
            private void ClickPick(int i, Keys mods) {
                if (i < 0) { if (mods == Keys.None) PickMany(new string[0]); return; }   // 빈 곳을 누르면 여러 장 고르기를 푼다
                System.Collections.Generic.HashSet<string> next = new System.Collections.Generic.HashSet<string>();
                if ((mods & Keys.Shift) != 0) for (int k = Math.Min(_sel, i); k <= Math.Max(_sel, i); k++) next.Add(_items[k].Key);
                else { next.UnionWith(_picked); if (!next.Remove(_items[i].Key)) next.Add(_items[i].Key); }
                PickMany(next);
            }
            // 끌어서 고르는 중에는 놓았을 때의 결과를 미리 보여 준다
            private bool ShowsPicked(int i) {
                if (!_banding) return IsPicked(_items[i]);
                if ((_bandMods & Keys.Control) != 0 && _picked.Contains(_items[i].Key)) return true;
                Rectangle r = At(_dragStrip ? _strip : _cells, i, _dragStrip ? _sx : _x);
                return r.Right > Math.Min(_downAt.X, _bandAt.X) && r.Left < Math.Max(_downAt.X, _bandAt.X);
            }
            private static Keys HeldKeys() {
#if PASTES_TEST
                return TestMods;   // 시험 중에 사용자가 누르고 있는 실제 키를 읽지 않게
#else
                return ModifierKeys & (Keys.Control | Keys.Shift);
#endif
            }

            // ---------- 움직임 ----------
            private static float Ease(double t) { t = Math.Max(0, Math.Min(1, t)); return (float)(1 - Math.Pow(1 - t, 3)); }
            private int Lift() { return _open0 < 0 ? 0 : (int)Math.Round(Ui.S(8) * (1 - Ease((_clock.ElapsedMilliseconds - _open0) / 150.0))); }
            public void StartOpen() { if (_open0 >= 0) _open0 = _clock.ElapsedMilliseconds; }
            private void Animate() {
                long now = _clock.ElapsedMilliseconds;
                if (_open0 >= 0) {
                    float k = Ease((now - _open0) / 150.0);
                    if (k >= 1) _open0 = -1;
                    Opacity = k; Top = _work.Bottom - Height - Ui.S(16) + Lift();
                }
                if (_slide0 >= 0) {
                    float k = Ease((now - _slide0) / 180.0);
                    _x = _x0 + (_x1 - _x0) * k; _sx = _sx0 + (_sx1 - _sx0) * k;
                    if (k >= 1) _slide0 = -1;
                    _area.Invalidate();
                }
                if (_open0 < 0 && _slide0 < 0) _anim.Stop();
            }
#if PASTES_TEST
            internal bool TestAnimating { get { return _anim.Enabled; } }
            internal DashLayout TestLayout { get { return _l; } }
            internal string TestTip { get { return _tipText + "|" + (_tipBtn.Visible ? _tipBtn.Text : ""); } }
            internal int TestSel { get { return _sel; } }
            internal static Keys TestMods;
            internal string TestPicked { get { string s = ""; for (int i = 0; i < _items.Count; i++) if (IsPicked(_items[i])) s += (s == "" ? "" : ",") + i; return s; } }
            internal float TestTargetX { get { return _x1; } }
            internal bool TestLoaded { get { return !_loading && _items.TrueForAll(i => i.Big != null || i.Missing || i.Failed || i.Saving); } }
#endif

            // ---------- 맨 위 안내 한 줄 ----------
            private void ReadTip() {
                _tipText = _tipMore = ""; _tipDo = null; _tipWarn = false;
                Notice fail = Notices.LastFailure;
                System.Collections.Generic.List<string> batch; DateTime at; bool cleared; lock (_accumLock) { batch = _lastSentBatch; at = _lastSentAt; cleared = _lastBatchCleared; }
                bool canRecall = batch != null && batch.Count > 0 && IsWithinUndoTime(at);
                if (_tip == Tip.Said) { _tipText = _said; _tipMore = _saidMore; }
                else if (_tip == Tip.Cut) { _tipText = "사진 " + _cut + "장을 지웠습니다"; if (_cutSaving > 0) _tipMore = "저장 중이던 " + _cutSaving + "장은 되돌릴 수 없습니다"; SetTip("되돌리기", Restore); }
                else if (_tip == Tip.Auto && fail != null) {
                    _tipWarn = true; _tipText = fail.Title; int dot = fail.Text.IndexOf(". ");
                    _tipMore = fail.At.ToString("HH:mm") + " · " + (dot > 0 ? fail.Text.Substring(0, dot) : fail.Text.TrimEnd('.'));
                    SetTip("확인함", () => { Notices.ClearFailure(); Say("실패 표시를 지웠습니다", ""); });
                } else if (canRecall) {
                    _tipText = (cleared ? "비운 사진 " : "보낸 사진 ") + batch.Count + "장"; _tipMore = cleared ? UNDO_SECONDS + "초 안에 복원할 수 있습니다" : "이미 보낸 것은 취소되지 않습니다";
                    SetTip("대기열에 복원", Recall);
                }
            }
            private void SetTip(string button, Action a) { _tipBtn.Under = _tipWarn ? Ui.WarnBack : Color.Empty; _tipBtn.Text = _tipBtn.AccessibleName = button; _tipDo = a; }
            // 단추를 누른 뒤에는 결과 글만 남긴다. 같은 자리에 다른 단추가 바로 나타나면 두 번 누를 때 잘못 눌린다
            private void Say(string text, string more) { _tip = Tip.Said; _said = text; _saidMore = more; Relayout(); }
            // 다음에 오는 알림(OnNotice)의 글을 결과로 보여 준다
            private void AwaitNotice() { _tip = Tip.Said; _said = _saidMore = ""; }
            public void OnNotice(Notice n) {
                if (n.Kind == NoticeKind.Bad) { _tip = Tip.Auto; Relayout(); }   // 앞 동작의 결과 글이 실패 안내를 가리지 않게
                else if ((n.Kind == NoticeKind.Info || n.Kind == NoticeKind.Warn) && _tip == Tip.Said && _said.Length == 0) Say(n.Title, n.Text.Replace("\n", " "));
            }

            // ---------- 동작 ----------
            private Item Cur { get { return _sel >= 0 && _sel < _items.Count ? _items[_sel] : null; } }
            private void Delete() { Remove(_items.FindAll(IsPicked)); }
            private void Remove(System.Collections.Generic.List<Item> targets) {   // Delete, X 단추, 메뉴가 함께 쓴다
                if (targets.Count == 0) return;
                _cut = DeletePhotos(targets.ConvertAll(x => x.Path), out _cutSaving);
                if (_cut == 0) { Reload(); return; }
                if (_cut == _cutSaving) { _tip = Tip.Said; _said = _cut == 1 ? "저장 중이던 사진을 지웠습니다" : "저장 중이던 사진 " + _cut + "장을 지웠습니다"; _saidMore = ""; } else _tip = Tip.Cut;
                Reload();
            }
            private void Shift(int d) { Item it = Cur; if (it == null || _picked.Count > 1) return; MovePhoto(it.Path, d, null); Reload(it.Path); }
            private void ClearAll() {
                object before = _lastSentBatch;
                AwaitNotice();
                ClearAccumulatedQueueWorkflow();
                if (!object.ReferenceEquals(before, _lastSentBatch)) _tip = Tip.Cleared;
                else { lock (_accumLock) if (_accumulatedImagePaths.Count > 0) _said = "지금은 비울 수 없습니다. 잠시 뒤 다시 누르세요"; }
                Reload();
            }
            private void Restore() { string p = FirstDeletedPath(); AwaitNotice(); RestoreDeletedImage(); Reload(p); }
            private void Recall() { AwaitNotice(); int n = _items.Count; RecallLastBatch(); Reload(null, true); if (_items.Count > n) { _picked.Clear(); PickAt(_items.Count - 1, false); } LoadNextPreview(); }
            private void Enlarge() {
                System.Collections.Generic.List<string> snap = new System.Collections.Generic.List<string>(); foreach (Item i in _items) snap.Add(i.Path);
                if (Cur != null && !Cur.Saving && !Cur.Missing) LightboxForm.ShowImage(snap, _sel, this);
            }

            protected override bool ProcessCmdKey(ref Message msg, Keys k) {
                bool repeat = ((long)msg.LParam & 0x40000000L) != 0;
                switch (k) {
                    case Keys.Left: Step(-1); return true;
                    case Keys.Right: Step(1); return true;
                    case Keys.Shift | Keys.Left: Shift(-1); return true;
                    case Keys.Shift | Keys.Right: Shift(1); return true;
                    case Keys.Delete: if (!repeat) Delete(); return true;
                    case Keys.Control | Keys.A: PickMany(_items.ConvertAll(x => x.Key)); return true;
                    case Keys.Control | Keys.Z: if (!repeat) Restore(); return true;
                    case Keys.Control | Keys.Shift | Keys.Z: if (!repeat) Recall(); return true;
                    case Keys.Escape: if (_dragging || _banding) CancelDrag(); else Dash.Close(true); return true;
                    case Keys.Space: if (_area.Focused || ActiveControl == null) { if (!repeat) Enlarge(); return true; } break;
                }
                return base.ProcessCmdKey(ref msg, k);
            }
            protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Look(e.Delta > 0 ? -1 : 1); }

            // ---------- 마우스 ----------
            private Rectangle At(Rectangle[] list, int i, float x) { Rectangle r = list[i]; r.X += (int)Math.Round(x); return r; }
            private int HitBig(Point p) { for (int i = 0; i < _cells.Length; i++) { Rectangle r = At(_cells, i, _x); r.Height += Ui.S(28); if (r.Contains(p)) return i; } return -1; }
            private int HitStrip(Point p) { if (_stripClip.Contains(p)) for (int i = 0; i < _strip.Length; i++) if (At(_strip, i, _sx).Contains(p)) return i; return -1; }
            private int Hit(Point p) { int i = HitStrip(p); return i >= 0 ? i : HitBig(p); }
            // 사진 오른쪽 위의 X 단추. 그리기와 누르기가 함께 쓴다
            private Rectangle XRect(int i) { Rectangle r = At(_cells, i, _x); int s = Ui.S(28), m = Ui.S(6); return new Rectangle(r.Right - s - m, r.Y + m, s, s); }
            private int HitX(Point p) { for (int i = 0; i < _cells.Length; i++) if (XRect(i).Contains(p)) return i; return -1; }
            private void HotX(int i) { if (i != _hotX) { _hotX = i; _area.Invalidate(); } }
            private bool Moved(MouseEventArgs e) { return Math.Max(Math.Abs(e.X - _downAt.X), Math.Abs(e.Y - _downAt.Y)) >= Ui.S(6); }

            // 그냥 누르면 바로 고르고 끌면 순서를 바꾼다. X와 여러 장 고르기는 뗄 때 정한다(누를 때 고르면 사진 줄이 움직여 다른 사진에 놓인다)
            private void AreaDown(object s, MouseEventArgs e) {
                _area.Focus();
                int x = HitX(e.Location), i = Hit(e.Location);
                if (e.Button == MouseButtons.Left) {
                    Keys mods = HeldKeys(); bool plain = x < 0 && mods == Keys.None;
                    _canEnlarge = plain && (e.Clicks < 2 || _canEnlarge);   // X를 두 번 누르는 사이 다른 사진이 그 자리에 와도 크게 보기로 가지 않게
                    _downAt = _bandAt = e.Location; _dragStrip = _l.Slide && _stripClip.Contains(e.Location);
                    if (x >= 0) { _xKey = _items[x].Key; return; }
                    if (!plain || i < 0) { _bandDown = true; _bandMods = mods; return; }
                    _dragKey = _items[i].Key;
                }
                if (i < 0) return;
                if (e.Button == MouseButtons.Right && IsPicked(_items[i])) PickAt(i, true); else Choose(i);
                if (e.Button == MouseButtons.Right) PhotoMenu(_items[i].Path, e.Location);
            }
            private void AreaMove(object s, MouseEventArgs e) {
                if (e.Button == MouseButtons.None) HotX(HitX(e.Location));
                if (_bandDown && e.Button == MouseButtons.Left && (_banding || Moved(e))) { _banding = true; _bandAt = e.Location; _area.Invalidate(); return; }
                if (_dragKey == null || e.Button != MouseButtons.Left || _items.Count < 2) return;
                if (!_dragging && !Moved(e)) return;
                _dragging = true; int at = 0; Rectangle[] list = _dragStrip ? _strip : _cells; float x = _dragStrip ? _sx : _x;
                while (at < list.Length) { Rectangle r = At(list, at, x); if (e.X < r.Left + r.Width / 2) break; at++; }
                if (at != _dropAt) { _dropAt = at; _area.Invalidate(); }
            }
            private void AreaUp(object s, MouseEventArgs e) {
                if (e.Button != MouseButtons.Left) return;
                if (_xKey != null) {
                    int x = HitX(e.Location); bool same = x >= 0 && _items[x].Key == _xKey;
                    CancelDrag();
                    if (same) Remove(new System.Collections.Generic.List<Item> { _items[x] });   // 고른 사진과 상관없이 그 한 장만
                    return;
                }
                if (_bandDown) {
                    bool band = _banding; Keys mods = _bandMods; System.Collections.Generic.List<string> keys = new System.Collections.Generic.List<string>();
                    if (band) for (int i = 0; i < _items.Count; i++) if (ShowsPicked(i)) keys.Add(_items[i].Key);
                    CancelDrag();
                    if (band) PickMany(keys); else ClickPick(Hit(e.Location), mods);
                    return;
                }
                string key = _dragKey; int to = _dropAt; bool drop = _dragging && to >= 0;
                CancelDrag();
                if (!drop) return;
                Item it = _items.Find(x => x.Key == key); if (it == null) return;
                int from = _items.IndexOf(it);
                if (to != from && to != from + 1) { MovePhoto(it.Path, 0, to < _items.Count ? _items[to].Path : null); Reload(it.Path); }
            }
            private void CancelDrag() { bool was = _dragging || _banding; _dragKey = _xKey = null; _dragging = _banding = _bandDown = false; _dropAt = -1; if (was) _area.Invalidate(); }
            private void PhotoMenu(string path, Point at) {
                if (_menu != null) _menu.Dispose();
                _menu = new ContextMenuStrip { Font = Ui.F(14), ShowImageMargin = false };
                Func<bool> exists = () => { if (File.Exists(path)) return true; Say("사진 파일을 찾지 못했습니다", ""); return false; };
                _menu.Items.Add("탐색기에서 열기", null, (s, e) => { try { if (exists()) { Process pr = Process.Start("explorer.exe", "/select,\"" + path + "\""); if (pr != null) pr.Dispose(); } } catch { } });
                _menu.Items.Add("사진 복사", null, (s, e) => {
                    try {
                        if (!exists()) return;
                        GuardExternal("Clipboard.SetImage(dashboard)");
                        using (MemoryStream ms = new MemoryStream(File.ReadAllBytes(path))) using (Bitmap bmp = new Bitmap(ms)) Clipboard.SetImage(bmp);
                        Say("사진을 복사했습니다", "");
                    } catch { Say("사진을 복사하지 못했습니다", ""); }
                });
                System.Collections.Generic.List<string> keys = _items.FindAll(IsPicked).ConvertAll(x => x.Key);   // 메뉴를 연 때 고른 것만
                _menu.Items.Add(keys.Count > 1 ? "선택한 " + keys.Count + "장 삭제" : "삭제", null, (s, e) => Remove(_items.FindAll(x => keys.Contains(x.Key))));
                _menu.Show(_area, at);
            }

            // ---------- 미리보기: 한 번에 한 장, 보이는 것부터, 다른 스레드에서 ----------
            // 아직 없거나 크기가 달라진 것 중 고른 사진에서 가장 가까운 것
            private Item FindNextPreview() {
                Item it = null; int best = int.MaxValue;
                for (int i = 0; i < _items.Count; i++) {
                    Item c = _items[i]; int d = Math.Abs(i - _sel);
                    if (d < best && !c.Saving && !c.Missing && !c.Failed && (c.Big == null || c.BigH != _l.Ph)) { it = c; best = d; }
                }
                return it;
            }
            // 한 장을 다른 스레드에서 읽고, 끝나면 다음 장을 이어서 읽는다. 읽는 중이면 바로 돌아간다
            private void LoadNextPreview() {
                if (_loading || IsDisposed) return;
                Item it = FindNextPreview(); if (it == null) return;
                _loading = true; string path = it.Path; int h = _l.Ph, sw = Ui.S(DashLayout.STRIP_W), sh = Ui.S(DashLayout.STRIP_H);
                Task.Run(() => {
                    Bitmap big = null, small = null; Size size = Size.Empty; bool missing = !File.Exists(path);
                    if (!missing) try {
                        using (FileStream fs = OpenShared(path)) using (Image img = Image.FromStream(fs, false, false)) {
                            size = img.Size;
                            big = Shrink(img, (int)Math.Floor(DashLayout.Aspect(size) * h), h); small = Shrink(big, sw, sh);
                        }
                    } catch (Exception ex) { Log("Dashboard preview failed: " + ex.Message); if (big != null) { big.Dispose(); big = null; } }
                    Dash.Post(() => {
                        _loading = false;
                        if (IsDisposed || !_items.Contains(it)) { if (big != null) big.Dispose(); if (small != null) small.Dispose(); }
                        else {
                            it.Missing = missing;
                            if (big == null) { if (++it.Tries >= 3) it.Failed = true; }
                            else {
                                Free(it); it.Big = big; it.Small = small; it.BigH = h;
                                bool shape = it.Size != size; it.Size = size; if (shape) { RememberPhotoSize(path, size); Relayout(); }
                            }
                            _area.Invalidate();
                        }
                        if (!IsDisposed) LoadNextPreview();
                    });
                });
            }
            private static void Free(Item it) { if (it.Big != null) it.Big.Dispose(); if (it.Small != null) it.Small.Dispose(); it.Big = it.Small = null; }

            // ---------- 그리기: 파일을 읽지 않는다 ----------
            private void PaintPhotos(Graphics g) {
                const TextFormatFlags MID = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
                int n = _items.Count;
                if (n == 0) { TextRenderer.DrawText(g, "모아 둔 사진이 없습니다", Ui.F(14), _area.ClientRectangle, Ui.Second, MID); return; }
                for (int i = 0; i < n; i++) {
                    Rectangle r = At(_cells, i, _x); if (r.Right < -4 || r.Left > _area.Width + 4) continue;
                    Item it = _items[i]; bool on = n > 1 && ShowsPicked(i);
                    using (SolidBrush b = new SolidBrush(Ui.Well)) g.FillRectangle(b, r);
                    if (it.Big != null) {
                        double k = Math.Min(1.0, Math.Min((double)r.Width / it.Big.Width, (double)r.Height / it.Big.Height)); int w = (int)(it.Big.Width * k), h = (int)(it.Big.Height * k);
                        g.DrawImage(it.Big, r.X + (r.Width - w) / 2, r.Y + (r.Height - h) / 2, w, h);
                    } else TextRenderer.DrawText(g, it.Saving ? "저장 중" : it.Missing ? "파일 없음" : it.Failed ? "미리보기 없음" : "", Ui.F(13), r, Ui.Second, MID | TextFormatFlags.WordBreak);
                    if (_dragging && it.Key == _dragKey) using (SolidBrush b = new SolidBrush(Color.FromArgb(140, Ui.Body))) g.FillRectangle(b, r);
                    Frame(g, r, on);
                    PaintX(g, XRect(i), i == _hotX);
                    if (n > 1) {
                        string no = (i + 1).ToString(); int pw = Math.Max(Ui.S(22), TextRenderer.MeasureText(no, Ui.F(13, true)).Width + Ui.S(4));
                        Rectangle pill = new Rectangle(r.X + (r.Width - pw) / 2, r.Bottom + Ui.S(8), pw, Ui.S(20));
                        if (on) { g.SmoothingMode = SmoothingMode.AntiAlias; using (GraphicsPath p = GetRoundedRectPath(pill.X, pill.Y, pill.Width, pill.Height, pill.Height / 2f)) using (SolidBrush b = new SolidBrush(Ui.Ring)) g.FillPath(b, p); g.SmoothingMode = SmoothingMode.None; }
                        TextRenderer.DrawText(g, no, Ui.F(13, true), pill, on ? Ui.RingText : Ui.Text, MID);
                    }
                }
                if (_l.Slide) {
                    g.SetClip(Rectangle.Inflate(_stripClip, Ui.S(3), Ui.S(3)));
                    for (int i = 0; i < n; i++) {
                        Rectangle r = At(_strip, i, _sx); if (r.Right < _stripClip.Left || r.Left > _stripClip.Right) continue;
                        Bitmap b = _items[i].Small; Size z = b != null ? b.Size : new Size(Ui.S(30), Ui.S(DashLayout.STRIP_H));
                        Rectangle m = new Rectangle(r.X + (r.Width - z.Width) / 2, r.Y + (r.Height - z.Height) / 2, z.Width, z.Height);
                        if (b != null) g.DrawImage(b, m); else using (SolidBrush br = new SolidBrush(Ui.Well)) g.FillRectangle(br, m);
                        Frame(g, m, ShowsPicked(i));
                    }
                    g.ResetClip();
                }
                if (_banding) {
                    Rectangle row = _dragStrip ? _stripClip : new Rectangle(0, _cells.Length > 0 ? _cells[0].Y : 0, _area.Width, _l.Ph);
                    int left = Math.Min(_downAt.X, _bandAt.X), w = Math.Abs(_downAt.X - _bandAt.X);
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(48, Ui.Ring))) g.FillRectangle(b, left, row.Y, w, row.Height);
                    using (Pen p = new Pen(Ui.Ring)) g.DrawRectangle(p, left, row.Y, w, row.Height - 1);
                }
                if (_dragging && _dropAt >= 0) {
                    Rectangle[] list = _dragStrip ? _strip : _cells; int half = (_dragStrip ? Ui.S(DashLayout.STRIP_GAP) : Ui.S(DashLayout.GAP)) / 2;
                    Rectangle r = At(list, Math.Min(_dropAt, n - 1), _dragStrip ? _sx : _x); int x = _dropAt < n ? r.Left - half : r.Right + half;
                    using (SolidBrush b = new SolidBrush(Ui.Ring)) g.FillRectangle(b, x - Ui.S(2), r.Top - Ui.S(3), Ui.S(4), r.Height + Ui.S(6));
                }
            }
            private static void PaintX(Graphics g, Rectangle r, bool hot) {
                bool hc = Ui.HighContrast; float k = r.Width / 28f;
                Color back = hc ? (hot ? Ui.Accent : Ui.Win) : hot ? Color.FromArgb(200, 40, 35) : Color.FromArgb(150, 0, 0, 0), fore = hc ? (hot ? Ui.AccentText : Ui.Text) : Color.White;   // 사진 위에 놓이므로 밝은 화면과 어두운 화면이 같은 색
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (SolidBrush b = new SolidBrush(back)) g.FillEllipse(b, r);
                using (Pen p = new Pen(hc ? Ui.Line : Color.FromArgb(110, 255, 255, 255))) g.DrawEllipse(p, r);
                using (Pen p = new Pen(fore, 2f * k)) { g.DrawLine(p, r.X + 9.5f * k, r.Y + 9.5f * k, r.X + 18.5f * k, r.Y + 18.5f * k); g.DrawLine(p, r.X + 18.5f * k, r.Y + 9.5f * k, r.X + 9.5f * k, r.Y + 18.5f * k); }
                g.SmoothingMode = SmoothingMode.None;
            }
            private static void Frame(Graphics g, Rectangle r, bool on) {
                int t = on ? Ui.S(3) : 1;
                using (SolidBrush b = new SolidBrush(on ? Ui.Ring : Ui.Line)) {
                    g.FillRectangle(b, r.X - t, r.Y - t, r.Width + 2 * t, t); g.FillRectangle(b, r.X - t, r.Bottom, r.Width + 2 * t, t);
                    g.FillRectangle(b, r.X - t, r.Y, t, r.Height); g.FillRectangle(b, r.Right, r.Y, t, r.Height);
                }
            }
            protected override void OnPaint(PaintEventArgs e) {
                const TextFormatFlags LEFT = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
                Graphics g = e.Graphics; int pad = Ui.S(DashLayout.PAD);
                if (_tipShown) {
                    Rectangle bar = new Rectangle(0, 0, Width, Ui.S(DashLayout.TIP));
                    if (_tipWarn) using (SolidBrush b = new SolidBrush(Ui.WarnBack)) g.FillRectangle(b, bar);
                    int x = pad, w = (_tipBtn.Visible ? _tipBtn.Left : Width) - Ui.S(12) - x;
                    if (_tipWarn) { g.SmoothingMode = SmoothingMode.AntiAlias; NoticeWindow.DrawIcon(g, NoticeKind.Bad, new RectangleF(x, Ui.S(14), Ui.S(20), Ui.S(20))); g.SmoothingMode = SmoothingMode.None; x += Ui.S(32); w -= Ui.S(32); }
                    bool two = _tipMore.Length > 0;
                    TextRenderer.DrawText(g, _tipText, Ui.F(14, true), new Rectangle(x, two ? Ui.S(5) : 0, w, two ? Ui.S(20) : bar.Height), Ui.Text, LEFT);
                    if (two) TextRenderer.DrawText(g, _tipMore, Ui.F(13), new Rectangle(x, Ui.S(25), w, Ui.S(18)), Ui.Second, LEFT);
                }
                int top = _area.Bottom;
                TextRenderer.DrawText(g, StatusLine(), Ui.F(16, true), new Rectangle(pad, top + Ui.S(13), _textRight - pad, Ui.S(22)), Ui.Text, LEFT);
                TextRenderer.DrawText(g, StatusSub(), Ui.F(13), new Rectangle(pad, top + Ui.S(37), _textRight - pad, Ui.S(18)), Ui.Second, LEFT);
                using (SolidBrush b = new SolidBrush(Ui.Line)) {
                    if (_clear.Visible) g.FillRectangle(b, _sepX, top + Ui.S(22), 1, Ui.S(24));
                    if (_tipShown && !_tipWarn) g.FillRectangle(b, 0, Ui.S(DashLayout.TIP) - 1, Width, 1);
                    if (Ui.HighContrast) { g.FillRectangle(b, 0, top, Width, 1); using (Pen p = new Pen(Ui.Line)) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1); }
                }
            }
            protected override void Dispose(bool disposing) {
                if (disposing) { _anim.Dispose(); _second.Dispose(); if (_menu != null) _menu.Dispose(); foreach (Item it in _items) Free(it); _items.Clear(); }
                base.Dispose(disposing);
            }
        }

        #endregion

        #region 20 사진 크게 보기
        // 역할: 사진 한 장을 크게 보고 앞뒤로 넘긴다.
        // 시작점: LightboxForm
        // 주의: 그림은 _cache가 가진다. 빌려 쓴 _image를 Dispose하지 않는다.

        class LightboxForm : Form {
            private Image _image;   // _cache가 가진 그림을 빌려 쓴다. 여기서 Dispose하지 않는다
            private System.Collections.Generic.List<string> _paths;   // 열 때의 대기열
            private int _index;
            private double _opacity = 0;
            private System.Windows.Forms.Timer _animTimer;
            // 앞뒤 한 장씩 미리 읽어 둔다
            private readonly System.Collections.Generic.Dictionary<int, Bitmap> _cache = new System.Collections.Generic.Dictionary<int, Bitmap>();
            private readonly object _cacheLock = new object();
            private volatile bool _closing = false;
            private Size _max; private readonly System.Collections.Generic.HashSet<int> _bad = new System.Collections.Generic.HashSet<int>();

            public static void ShowImage(System.Collections.Generic.List<string> paths, int index, Form owner) {
                if (paths == null || paths.Count == 0) return;
                if (index < 0) index = 0;
                if (index >= paths.Count) index = paths.Count - 1;
                try {
                    LightboxForm form = new LightboxForm(paths, index);
                    form.Show(owner);
                    try { form.Activate(); } catch { }
                } catch (Exception ex) {
                    Program.Log("LightboxForm ShowImage failed: " + ex.Message);
                }
            }
            public LightboxForm(System.Collections.Generic.List<string> paths, int index) {
                _paths = paths;
                _index = index;
                this.FormBorderStyle = FormBorderStyle.None;
                this.WindowState = FormWindowState.Maximized;
                this.BackColor = Color.Black;
                this.Opacity = 0;
                this.ShowInTaskbar = false;
                this.TopMost = true;
                this.KeyPreview = true;
                this.SetStyle(ControlStyles.DoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
                this.Click += (s, e) => this.Close();
                this.Deactivate += (s, e) => this.Close();
                foreach (Screen sc in Screen.AllScreens) _max = new Size(Math.Max(_max.Width, sc.Bounds.Width * 9 / 10), Math.Max(_max.Height, sc.Bounds.Height * 9 / 10));
                IntPtr made = Handle;   // 다 읽은 사진을 받을 수 있게
                LoadIndex(_index);
                _animTimer = new System.Windows.Forms.Timer();
                _animTimer.Interval = 10;
                _animTimer.Tick += (s, e) => {
                    if (this.IsDisposed) return;
                    _opacity += 0.1;
                    if (_opacity >= 0.95) { _opacity = 0.95; _animTimer.Stop(); }
                    this.Opacity = _opacity;
                };
                _animTimer.Start();
            }

            // 테두리 없는 창에서도 화살표를 받는다
            protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
                if (keyData == Keys.Escape || keyData == Keys.Space) { this.Close(); return true; }
                if (keyData == Keys.Left)  { Navigate(-1); return true; }
                if (keyData == Keys.Right) { Navigate(1); return true; }
                return base.ProcessCmdKey(ref msg, keyData);
            }
            protected override void OnMouseWheel(MouseEventArgs e) {
                base.OnMouseWheel(e);
                Navigate(e.Delta > 0 ? -1 : 1);   // 위로 굴리면 이전
            }
            private void Navigate(int delta) {
                if (_paths == null || _paths.Count <= 1) return;
                int ni = _index + delta;
                if (ni < 0) ni = 0;
                if (ni >= _paths.Count) ni = _paths.Count - 1;
                if (ni != _index) LoadIndex(ni);
            }
            // 돌려준 그림은 _cache에 넣어 관리한다
            private Bitmap DecodeFile(string path) {
                try { using (FileStream fs = OpenShared(path)) using (Image img = Image.FromStream(fs, false, false)) return Shrink(img, _max.Width, _max.Height); }
                catch (Exception ex) { Program.Log("LightboxForm DecodeFile failed: " + ex.Message); return null; }
            }
            private void EvictExcept(int center) {
                System.Collections.Generic.List<Bitmap> kill = new System.Collections.Generic.List<Bitmap>();
                lock (_cacheLock) {
                    foreach (int k in new System.Collections.Generic.List<int>(_cache.Keys))
                        if (k < center - 1 || k > center + 1) { kill.Add(_cache[k]); _cache.Remove(k); }
                }
                foreach (Bitmap b in kill) { try { b.Dispose(); } catch { } }
            }
            private void Preload(int ti, int waitMs) {
                Thread th = new Thread(() => {
                    try { Thread.Sleep(waitMs); } catch { }   // 그사이 다른 사진으로 넘어갔으면 파일을 읽지 않는다
                    if (_closing || Math.Abs(ti - _index) > 1) return;
                    lock (_cacheLock) { if (_cache.ContainsKey(ti)) return; }
                    Bitmap dec = DecodeFile(_paths[ti]);
                    bool keep = false;
                    lock (_cacheLock) {
                        if (dec == null) _bad.Add(ti);
                        else if (!_closing && Math.Abs(ti - _index) <= 1 && !_cache.ContainsKey(ti)) { _cache[ti] = dec; keep = true; }
                    }
                    if (!keep && dec != null) dec.Dispose();
                    try { if (!_closing) BeginInvoke((Action)(() => { if (ti == _index && !IsDisposed) ShowCurrent(); })); } catch (InvalidOperationException) { }
                });
                th.IsBackground = true; th.Start();
            }
            private void ShowCurrent() { Bitmap b; lock (_cacheLock) _cache.TryGetValue(_index, out b); _image = b; Invalidate(); }
            private void LoadIndex(int i) {
                if (_paths == null || i < 0 || i >= _paths.Count) return;
                _index = i; ShowCurrent();   // 아직 없으면 null이고, 다 읽으면 다시 그린다
                EvictExcept(i);
                if (_image == null) Preload(i, 0);
                foreach (int t in new int[] { i + 1, i - 1 }) if (t >= 0 && t < _paths.Count) Preload(t, 50);
            }

            // 사진과 아래쪽 안내 글. 아직 읽는 중이거나 열지 못했으면 글만 보인다
            protected override void OnPaint(PaintEventArgs e) {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;

                if (_image != null) {
                    float screenAspect = (float)this.Width / this.Height;
                    float imageAspect = (float)_image.Width / _image.Height;
                    float w, h;
                    if (imageAspect > screenAspect) {
                        w = this.Width * 0.9f;
                        h = w / imageAspect;
                    } else {
                        h = this.Height * 0.9f;
                        w = h * imageAspect;
                    }
                    float x = (this.Width - w) / 2f;
                    float y = (this.Height - h) / 2f;

                    RectangleF imgRect = new RectangleF(x, y, w, h);
                    using (SolidBrush shadowBrush = new SolidBrush(Color.FromArgb(120, 0, 0, 0))) {
                        g.FillRectangle(shadowBrush, x + 5, y + 5, w, h);
                    }
                    g.DrawImage(_image, imgRect);
                    using (Pen borderPen = new Pen(Color.FromArgb(100, 255, 255, 255), 1.5f)) {
                        g.DrawRectangle(borderPen, x, y, w, h);
                    }
                }

                else {
                    bool bad; lock (_cacheLock) bad = _bad.Contains(_index);
                    TextRenderer.DrawText(g, bad ? "사진을 열지 못했습니다" : "사진을 여는 중", Ui.F(16), ClientRectangle, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }

                if (_paths != null && _paths.Count > 1) {
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(235, 255, 255, 255)))
                    using (SolidBrush bg = new SolidBrush(Color.FromArgb(140, 0, 0, 0))) {
                        Font f = Ui.F(14, true);
                        string txt = string.Format("{0} / {1}    ← → 또는 휠로 넘기기 · Esc로 닫기", _index + 1, _paths.Count);
                        SizeF sz = g.MeasureString(txt, f);
                        float px = (this.Width - sz.Width) / 2f, py = this.Height - 52;
                        g.FillRectangle(bg, px - 14, py - 7, sz.Width + 28, sz.Height + 14);
                        g.DrawString(txt, f, b, px, py);
                    }
                }
            }
            protected override void Dispose(bool disposing) {
                _closing = true;
                if (disposing) {
                    lock (_cacheLock) {
                        foreach (Bitmap b in _cache.Values) { try { b.Dispose(); } catch { } }
                        _cache.Clear();
                    }
                    _image = null;   // _cache가 이미 없앴다
                    if (_animTimer != null) {
                        try { _animTimer.Stop(); _animTimer.Dispose(); } catch { }
                        _animTimer = null;
                    }
                }
                base.Dispose(disposing);
            }
        }

        #endregion

        #region 21 화면 공용 요소
        // 역할: 새 화면이 함께 쓰는 색, 배율, 글꼴, 창 틀, 단추.
        // 주의: Ui.F가 준 글꼴은 Dispose하지 않는다.

        // 새 화면이 함께 쓰는 색, 배율, 글꼴. 창을 열 때 Refresh로 Windows 설정을 다시 읽는다
        internal static class Ui {
            public static float Scale = 1f;
            public static bool Dark, HighContrast, Animate = true;
            public static Color Win, Body, Btn, Text, Second, Line, Well, Red, Off, Accent, AccentText, Ring, RingText, Ok, Warn, WarnBack;
            private static readonly PrivateFontCollection[] _pfc = new PrivateFontCollection[2];   // [0]=Regular, [1]=SemiBold. 프로세스가 끝날 때까지 유지
            [ThreadStatic] private static System.Collections.Generic.Dictionary<int, Font> _fonts;   // Font는 스레드 사이에서 함께 쓰면 안 된다
            [DllImport("gdi32.dll")] private static extern IntPtr AddFontMemResourceEx(IntPtr pbFont, uint cbFont, IntPtr pdv, ref uint pcFonts);
            [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

            static Ui() { Refresh(); }

#if PASTES_TEST
            public static bool TestFixed;
#endif
            public static void Refresh() {
#if PASTES_TEST
                if (TestFixed) return;
#endif
                try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) Scale = Math.Max(1f, g.DpiX / 96f); } catch { }
                bool dark = false;
                try {
                    object v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                    dark = v is int && (int)v == 0;
                } catch { }
                try { uint a = 1; if (SystemParametersInfo(0x1042, 0, ref a, 0)) Animate = a != 0; } catch { }   // SPI_GETCLIENTAREAANIMATION
                SetTheme(dark, SystemInformation.HighContrast);
            }
            public static void SetTheme(bool dark, bool highContrast) {
                Dark = dark; HighContrast = highContrast;
                if (highContrast) {
                    Win = Body = Well = WarnBack = SystemColors.Window; Btn = SystemColors.Control;
                    Text = Second = Red = Ok = Warn = Line = SystemColors.WindowText; Off = SystemColors.GrayText;
                    Accent = Ring = SystemColors.Highlight; AccentText = RingText = SystemColors.HighlightText;
                    return;
                }
                Win = C(dark, 0xFFFFFF, 0x1F2022); Body = C(dark, 0xECEDF0, 0x2A2B2E); Btn = C(dark, 0xECEDF0, 0x3A3B3F);
                Text = C(dark, 0x1D1D1F, 0xF5F5F7); Second = C(dark, 0x5F5F64, 0xB0B0B6); Line = C(dark, 0xD5D7DC, 0x48494E);
                Well = C(dark, 0xE3E5E9, 0x232427); Red = C(dark, 0xB3261E, 0xFF9D94); Off = C(dark, 0xB4B6BC, 0x6E7077);
                Accent = C(dark, 0x0068D1, 0x0A6EDC); AccentText = Color.White; Ring = C(dark, 0x0068D1, 0x65AFFF); RingText = C(dark, 0xFFFFFF, 0x101113);
                Ok = C(dark, 0x176D3A, 0x5CC98A); Warn = C(dark, 0xA74600, 0xFFB057); WarnBack = C(dark, 0xFFF1E3, 0x352B22);
            }
            private static Color C(bool dark, int light, int darkRgb) { return Color.FromArgb(unchecked((int)0xFF000000) | (dark ? darkRgb : light)); }
            public static int S(double px) { return (int)Math.Round(px * Scale); }

            // 키보드 훅을 걸기 전에 한 번 부른다. 실패하면 맑은 고딕으로 그린다.
            public static void LoadFonts() {
                string[] names = { "Pretendard-Regular.ttf", "Pretendard-SemiBold.ttf" };
                for (int i = 0; i < 2; i++) {
                    if (_pfc[i] != null) continue;
                    try {
                        byte[] d;
                        using (Stream st = typeof(Program).Assembly.GetManifestResourceStream(names[i])) {
                            if (st == null) { Log("Font resource missing: " + names[i]); continue; }
                            using (MemoryStream ms = new MemoryStream()) { st.CopyTo(ms); d = ms.ToArray(); }
                        }
                        IntPtr p = Marshal.AllocCoTaskMem(d.Length);   // GDI+가 계속 읽으므로 해제하지 않는다
                        Marshal.Copy(d, 0, p, d.Length);
                        PrivateFontCollection c = new PrivateFontCollection();
                        c.AddMemoryFont(p, d.Length);
                        uint n = 0; AddFontMemResourceEx(p, (uint)d.Length, IntPtr.Zero, ref n);   // TextRenderer(GDI)용
                        if (c.Families.Length > 0) _pfc[i] = c;
                    } catch (Exception ex) { Log("Font load failed: " + names[i] + " " + ex.Message); }
                }
            }
            public static bool FontsLoaded { get { return _pfc[0] != null && _pfc[1] != null; } }
            // px는 100% 배율 기준. 받은 쪽에서 Dispose하지 않는다.
            public static Font F(float px, bool semi = false) {
                if (_fonts == null) _fonts = new System.Collections.Generic.Dictionary<int, Font>();
                int size = S(px), key = size * 2 + (semi ? 1 : 0);
                Font f;
                if (_fonts.TryGetValue(key, out f)) return f;
                try {
                    if (FontsLoaded) f = new Font(_pfc[semi ? 1 : 0].Families[0], size, FontStyle.Regular, GraphicsUnit.Pixel);   // SemiBold는 글꼴 자체가 굵다
                } catch (Exception ex) { Log("Font create failed: " + ex.Message); }
                if (f == null) f = new Font(HotKeyForm.KoreanFamily, size, semi ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
                _fonts[key] = f;
                return f;
            }

            // 둥근 모서리(Windows 11 기본 기능, 10은 창 모양을 자름)와 캡처 제외
            public static void StyleWindow(Form f) {
                try { SetWindowDisplayAffinity(f.Handle, 0x11); } catch { }
                int v = 2, hr = -1;
                try { hr = DwmSetWindowAttribute(f.Handle, 33, ref v, 4); } catch { }
                if (hr != 0) using (GraphicsPath p = GetRoundedRectPath(0, 0, f.Width, f.Height, S(8))) { Region old = f.Region; f.Region = new Region(p); if (old != null) old.Dispose(); }
            }
        }

        // 설정·설명서·최근 알림 창. 제목 줄, 옮기기, 닫기는 Windows 기본 기능을 쓴다
        internal class PlainForm : Form {
            protected const TextFormatFlags WRAP = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | (TextFormatFlags)0x80000;   // 0x80000: 한글 낱말 중간에서 줄을 나누지 않는다
            private static Icon _appIcon;
            protected PlainForm(string title, int w, int h) {
                if (!Dash.Visible) Ui.Refresh();
                Text = title; AutoScaleMode = AutoScaleMode.None; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; if (_appIcon == null) using (Stream st = typeof(Program).Assembly.GetManifestResourceStream("app_icon.ico")) if (st != null) _appIcon = new Icon(st); if (_appIcon != null) Icon = _appIcon;
                StartPosition = FormStartPosition.CenterScreen; KeyPreview = true; DoubleBuffered = true; BackColor = Ui.Win; ForeColor = Ui.Text; Font = Ui.F(14);
                ClientSize = new Size(Ui.S(w), Math.Min(Ui.S(h), Screen.PrimaryScreen.WorkingArea.Height - Ui.S(64)));
            }
            [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] private static extern int SetWindowTheme(IntPtr hwnd, string app, string ids);
            protected static void DarkScroll(Control c) { if (Ui.Dark && !Ui.HighContrast) c.HandleCreated += (s, e) => { try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { } }; }
            protected DashButton Btn(string text, int x, int y, int w, Action a) { DashButton b = new DashButton(text, null) { Bounds = new Rectangle(Ui.S(x), y, Ui.S(w), Ui.S(36)) }; b.Click += (s, e) => a(); Controls.Add(b); return b; }
            protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); int v = Ui.Dark ? 1 : 0; try { DwmSetWindowAttribute(Handle, 20, ref v, 4); } catch { } }
            protected override void OnShown(EventArgs e) { base.OnShown(e); Activate(); }
            protected override bool ProcessCmdKey(ref Message m, Keys k) { if (k == Keys.Escape) { Close(); return true; } return base.ProcessCmdKey(ref m, k); }
        }

        // 같은 창이 열려 있으면 그것을 앞으로 가져온다. UI 스레드에서 부른다
        private static void ShowOne<T>() where T : Form, new() {
            foreach (Form f in Application.OpenForms) if (f is T) { f.WindowState = FormWindowState.Normal; f.Activate(); return; }
            new T().Show();
        }

        internal sealed class TextForm : PlainForm {
            public TextForm(string title, string text) : base(title, 520, 420) {
                TextBox t = new TextBox { Multiline = true, ReadOnly = true, WordWrap = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, BackColor = Ui.Win, ForeColor = Ui.Text, Dock = DockStyle.Fill, AccessibleName = title };
                t.Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n"); t.Select(0, 0);
                Padding = new Padding(Ui.S(20), Ui.S(16), Ui.S(4), Ui.S(16)); DarkScroll(t); Controls.Add(t);
            }
        }

        internal sealed class DashButton : Button {
            public bool Red, Ghost, Dim;   // Dim: 지금은 할 일이 없음(초점은 그대로 받는다)
            public int Glyph;                       // 1 이전, 2 다음, 3 설명서
            public Color Under = Color.Empty;       // 단추가 놓인 바탕이 창 바탕과 다를 때
            private bool _hover;
            private sealed class Acc : ButtonBaseAccessibleObject { private readonly DashButton _b; public Acc(DashButton b) : base(b) { _b = b; } public override AccessibleStates State { get { return base.State | (_b.Dim ? AccessibleStates.Unavailable : 0); } } }
            protected override AccessibleObject CreateAccessibilityInstance() { return new Acc(this); }
            public DashButton(string text, string name) { Text = text; AccessibleName = name ?? text; FlatStyle = FlatStyle.Flat; SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); }
            protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
            protected override void OnPaint(PaintEventArgs e) {
                Graphics g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
                Color under = Under.IsEmpty ? Parent.BackColor : Under;
                g.Clear(under);
                Color back = Ghost ? under : Ui.Btn, fore = Dim ? Ui.Off : Red ? Ui.Red : Glyph == 3 ? Ui.Second : Ui.Text;
                if (_hover && !Dim) back = Ui.HighContrast ? Ui.Btn : Color.FromArgb((back.R * 9 + Ui.Text.R) / 10, (back.G * 9 + Ui.Text.G) / 10, (back.B * 9 + Ui.Text.B) / 10);
                using (GraphicsPath p = GetRoundedRectPath(1, 1, Width - 3, Height - 3, Ui.S(8))) {
                    using (SolidBrush b = new SolidBrush(back)) g.FillPath(b, p);
                    if (Ui.HighContrast && !Ghost) using (Pen pen = new Pen(Ui.Line)) g.DrawPath(pen, p);
                    if (Focused && ShowFocusCues) using (Pen pen = new Pen(Ui.Ring, Ui.S(2))) g.DrawPath(pen, p);
                }
                if (Glyph == 0) { TextRenderer.DrawText(g, Text, Ui.F(14, true), ClientRectangle, fore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine); return; }
                float cx = Width / 2f, cy = Height / 2f, u = Ui.Scale;
                using (Pen pen = new Pen(fore, (Glyph == 3 ? 1.5f : 2f) * u)) {
                    pen.StartCap = pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                    if (Glyph == 3) { g.DrawEllipse(pen, cx - 8 * u, cy - 8 * u, 16 * u, 16 * u); TextRenderer.DrawText(g, "?", Ui.F(12, true), ClientRectangle, fore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter); }
                    else { float d = Glyph == 1 ? 1 : -1; g.DrawLines(pen, new PointF[] { new PointF(cx + 2 * d * u, cy - 5 * u), new PointF(cx - 3 * d * u, cy), new PointF(cx + 2 * d * u, cy + 5 * u) }); }
                }
            }
        }

        // 비율을 지켜 maxW×maxH 안으로 줄인다. 원본보다 키우지 않는다.
        internal static Bitmap Shrink(Image src, int maxW, int maxH) {
            double k = Math.Min(1.0, Math.Min((double)maxW / src.Width, (double)maxH / src.Height));
            Bitmap b = new Bitmap(Math.Max(1, (int)Math.Round(src.Width * k)), Math.Max(1, (int)Math.Round(src.Height * k)), PixelFormat.Format32bppPArgb);
            try {
                using (Graphics g = Graphics.FromImage(b)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.DrawImage(src, 0, 0, b.Width, b.Height); }
                return b;
            } catch { b.Dispose(); throw; }
        }

        private static GraphicsPath GetRoundedRectPath(float x, float y, float w, float h, float r) {
            GraphicsPath path = new GraphicsPath();
            if (r <= 0) { path.AddRectangle(new RectangleF(x, y, w, h)); return path; }
            float d = r * 2f;
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        #endregion

        #region 22 사용설명서와 라이선스
        // 역할: 사용설명서와 글꼴 라이선스 창.
        // 주의: 키나 동작이 바뀌면 GuideForm의 글도 고친다.

        public static void ShowGuideForm() { Dash.Post(ShowOne<GuideForm>); }

        // 사용설명서
        internal sealed class GuideForm : PlainForm {
            private readonly System.Collections.Generic.List<string[]> _rows = new System.Collections.Generic.List<string[]>();   // 제목, 키, 설명
            private readonly Panel _scroll = new Panel(); private readonly Control _page = new Control();
            public GuideForm() : base("PASTES+ 사용설명서", 560, 640) {
                TopMost = true; ShowInTaskbar = false;
                string cap = CaptureKeyName(), clip = ClipboardKeyName(), send = SendKeyName(), dash = DashHotkey == 0 ? "" : DashboardKeyName();
                _rows.Add(new string[] { "화면 캡처", cap, "화면에서 필요한 곳을 끌어서 고르면 대기열에 모입니다. 최대 " + MAX_QUEUE + "장까지 모을 수 있습니다." });
                _rows.Add(new string[] { "복사한 사진 모으기", clip, "브라우저에서 사진을 복사(Ctrl+C)한 뒤 누르면 대기열에 모입니다." });
                _rows.Add(new string[] { "모두 보내기", send, "카카오톡 대화방에서 누르면 모은 사진을 순서대로 보냅니다. " + CONFIRM_COUNT + "장 이상이면 한 번 더 눌러야 보냅니다.\n휴대폰 연결에는 한 번에 2장씩 입력 칸에 붙습니다. 붙은 사진을 보낸 뒤 " + KeyObj(send) + " 다시 누르면 다음 2장이 붙습니다." });
                _rows.Add(new string[] { "대시보드 열기", dash, (dash == "" ? "" : "크롬·엣지·웨일, 카카오톡, 휴대폰 연결, 바탕화면에서 누릅니다. ") + (DoubleSpaceDashboardEnabled ? "글을 쓰는 중이 아닐 때 Space를 빠르게 두 번 눌러도 열립니다. 엑셀에서는 Space로 열리지 않습니다. " : "") + "트레이 아이콘을 눌러도 됩니다. 바깥을 누르거나 Esc를 누르면 닫힙니다." });
                _rows.Add(new string[] { "대시보드에서", "", "← → 또는 마우스 휠: 사진 고르기\nShift + ← →, 끌기: 순서 바꾸기\nSpace, 두 번 누르기: 크게 보기\n사진의 X: 그 사진 지우기\nCtrl + 클릭, Shift + 클릭, Ctrl + 끌기, Ctrl + A: 여러 장 고르기\nDelete: 고른 사진 모두 지우기\nCtrl + Z: 마지막에 지운 사진 되돌리기\n" + send + ": 대시보드 닫기. 대화방에서 한 번 더 누르면 전송" });
                _rows.Add(new string[] { "모두 비우기", "Shift + " + send, "모아 둔 사진을 모두 비웁니다." });
                _rows.Add(new string[] { "대기열에 복원", "Ctrl + Shift + Z", "보내거나 비운 사진을 " + UNDO_SECONDS + "초 안에 대기열로 다시 가져옵니다. 이미 보낸 것은 취소되지 않습니다. 이 키는 대시보드에서 동작하고, 트레이 메뉴에서도 할 수 있습니다." });
                _rows.Add(new string[] { "전송을 확인해야 할 때", "", "문제가 있으면 알림이 뜨고 트레이 아이콘에 주황색 점이 남습니다. 대시보드에서 내용을 보고 확인함을 누르면 지워집니다." });
                int by = ClientSize.Height - Ui.S(52);
                Btn("연습해 보기", 20, by, 116, () => { Close(); StartSandbox(); }); Btn("글꼴 라이선스", 144, by, 124, ShowFontLicense); Btn("닫기", 456, by, 84, Close);
                _scroll.Bounds = new Rectangle(0, 0, ClientSize.Width, by - Ui.S(16)); _scroll.AutoScroll = true; DarkScroll(_scroll); Controls.Add(_scroll);
                _page.Width = _scroll.Width - SystemInformation.VerticalScrollBarWidth; _page.AccessibleName = string.Join("\n", _rows.ConvertAll(r => string.Join(" ", r)).ToArray());
                using (Graphics g = CreateGraphics()) _page.Height = Draw(g, false);
                _page.Paint += (s, e) => Draw(e.Graphics, true); _scroll.Controls.Add(_page);
            }
            private int Draw(Graphics g, bool paint) {
                int x = Ui.S(20), y = Ui.S(20), w = _page.Width - Ui.S(40);
                foreach (string[] r in _rows) {
                    int kw = r[1] == "" ? 0 : TextRenderer.MeasureText(g, r[1], Ui.F(12, true)).Width + Ui.S(12), h = TextRenderer.MeasureText(g, r[2], Ui.F(13), new Size(w, int.MaxValue), WRAP).Height;
                    if (paint) {
                        TextRenderer.DrawText(g, r[0], Ui.F(15, true), new Point(x, y), Ui.Text);
                        if (kw > 0) {
                            Rectangle k = new Rectangle(x + w - kw, y - Ui.S(2), kw, Ui.S(24));
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            using (GraphicsPath p = GetRoundedRectPath(k.X, k.Y, k.Width - 1, k.Height - 1, Ui.S(6))) using (SolidBrush b = new SolidBrush(Ui.Btn)) using (Pen pen = new Pen(Ui.Line)) { g.FillPath(b, p); g.DrawPath(pen, p); }
                            TextRenderer.DrawText(g, r[1], Ui.F(12, true), k, Ui.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                        }
                        TextRenderer.DrawText(g, r[2], Ui.F(13), new Rectangle(x, y + Ui.S(26), w, h), Ui.Second, WRAP);
                    }
                    y += Ui.S(26) + h + Ui.S(20);
                }
                return y;
            }
            protected override bool ProcessCmdKey(ref Message m, Keys k) {
                int d = k == Keys.Down ? 48 : k == Keys.Up ? -48 : k == Keys.PageDown ? 400 : k == Keys.PageUp ? -400 : 0;
                if (d != 0) { _scroll.AutoScrollPosition = new Point(0, Math.Max(0, -_scroll.AutoScrollPosition.Y + Ui.S(d))); return true; }
                return base.ProcessCmdKey(ref m, k);
            }
            protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); _scroll.AutoScrollPosition = new Point(0, Math.Max(0, -_scroll.AutoScrollPosition.Y - Math.Sign(e.Delta) * Ui.S(96))); }
        }

        private static void ShowFontLicense() {
            string t = "라이선스 글을 읽지 못했습니다.";
            using (Stream st = typeof(Program).Assembly.GetManifestResourceStream("Pretendard-LICENSE.txt")) if (st != null) using (StreamReader r = new StreamReader(st, Encoding.UTF8)) t = r.ReadToEnd();
            new TextForm("글꼴 라이선스 (Pretendard)", t) { TopMost = true }.Show();
        }

        #endregion

        #region 23 연습 모드
        // 역할: 실제로 보내지 않고 캡처와 전송을 연습하는 창.
        // 주의: 진짜 대기열, 클립보드, 카카오톡을 건드리지 않는다. 대기열과 임시 폴더가 따로 있다.

        private static void StartSandbox() {   // 한 번에 하나만. 둘이면 하나를 닫을 때 남은 창의 연습 상태가 풀린다
            if (Interlocked.CompareExchange(ref _sandboxOpen, 1, 0) != 0) { SandboxForm sb = _activeSandbox; try { if (sb != null) sb.BeginInvoke((Action)sb.Activate); } catch (InvalidOperationException) { } return; }
            Thread t = new Thread(() => { try { Application.Run(new SandboxForm()); } finally { Interlocked.Exchange(ref _sandboxOpen, 0); } }); t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start();
        }

        public class SandboxForm : Form {
            private Panel headerPanel;
            private Panel inputPanel;
            private Label titleLabel;
            private Label statusLabel;
            private ProgressBar mockProgress;
            private Button btnClose;
            private Button btnCapture;
            private Button btnSend;
            private FlowLayoutPanel chatFlow;
            private TextBox txtMessage;
            private int mockSnipIndex = 1;
            private static readonly string SandboxDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PASTES_plus_temp", "__sandbox__");
            // 연습용 대기열. 진짜 대기열은 건드리지 않는다
            private readonly System.Collections.Generic.List<string> _mockQueue = new System.Collections.Generic.List<string>();
            private readonly string _cap = CaptureKeyName(), _send = SendKeyName();

            public SandboxForm() {
                this.Text = "PASTES+ 연습";
                this.Size = new Size(480, 580);
                this.FormBorderStyle = FormBorderStyle.FixedSingle;
                this.MaximizeBox = false;
                this.MinimizeBox = false;
                this.StartPosition = FormStartPosition.CenterScreen;
                this.BackColor = Ui.Body;

                Font fontBold = Ui.F(14, true), fontRegular = Ui.F(13);

                BuildHeader(fontBold, fontRegular);
                BuildChat();
                BuildInput(fontBold, fontRegular);

                this.Controls.Add(chatFlow);
                this.Controls.Add(mockProgress);
                this.Controls.Add(headerPanel);
                this.Controls.Add(inputPanel);

                this.Scale(new SizeF(Ui.Scale, Ui.Scale));   // 위 숫자는 100% 배율 기준

                this.Load += (s, e) => {
                    Program._sandboxMode = true;
                    Program._activeSandbox = this;
                    AddSystemMessage("연습을 시작합니다. 실제로 보내지지 않습니다.");
                    AddSystemMessage(KeyObj(_cap) + " 눌러 화면을 두세 번 캡처해 보세요.");
                };

                this.FormClosed += (s, e) => {
                    Program._sandboxMode = false;
                    Program._activeSandbox = null;
                    // 연습용 하위 폴더만 지운다
                    try { if (Directory.Exists(SandboxDir)) Directory.Delete(SandboxDir, true); } catch { }
                };
            }

            // 맨 위: 제목, 안내, [닫기]
            private void BuildHeader(Font fontBold, Font fontRegular) {
                headerPanel = new Panel();
                headerPanel.Dock = DockStyle.Top;
                headerPanel.Height = 60;
                headerPanel.BackColor = Ui.Win;

                titleLabel = new Label();
                titleLabel.Text = "연습용 대화방";
                titleLabel.Font = fontBold;
                titleLabel.ForeColor = Ui.Text;
                titleLabel.Location = new Point(15, 12);
                titleLabel.AutoSize = true;

                statusLabel = new Label();
                statusLabel.Text = "이 창이 열려 있는 동안 " + _cap + "·" + _send + " 키는 여기서만 동작합니다";
                statusLabel.Font = Ui.F(12);
                statusLabel.ForeColor = Ui.Second;
                statusLabel.Location = new Point(15, 34);
                statusLabel.Width = 350;
                statusLabel.Height = 20;

                btnClose = new Button();
                btnClose.Text = "닫기";
                btnClose.Font = fontRegular;
                btnClose.FlatStyle = FlatStyle.Flat;
                btnClose.FlatAppearance.BorderSize = 1;
                btnClose.FlatAppearance.BorderColor = Ui.Line;
                btnClose.ForeColor = Ui.Text;
                btnClose.Size = new Size(60, 26);
                btnClose.Location = new Point(400, 15);
                btnClose.Click += (s, e) => this.Close();

                headerPanel.Controls.Add(titleLabel);
                headerPanel.Controls.Add(statusLabel);
                headerPanel.Controls.Add(btnClose);
            }

            private void BuildChat() {
                mockProgress = new ProgressBar();
                mockProgress.Dock = DockStyle.Top;
                mockProgress.Height = 4;
                mockProgress.Style = ProgressBarStyle.Continuous;
                mockProgress.Visible = false;

                chatFlow = new FlowLayoutPanel();
                chatFlow.Dock = DockStyle.Fill;
                chatFlow.AutoScroll = true;
                chatFlow.FlowDirection = FlowDirection.TopDown;
                chatFlow.WrapContents = false;
                chatFlow.BackColor = Ui.Body;
                chatFlow.Padding = new Padding(10);
            }

            // 맨 아래: 사용법, [캡처], [보내기]
            private void BuildInput(Font fontBold, Font fontRegular) {
                inputPanel = new Panel();
                inputPanel.Dock = DockStyle.Bottom;
                inputPanel.Height = 80;
                inputPanel.BackColor = Ui.Win;

                txtMessage = new TextBox();
                txtMessage.Multiline = true;
                txtMessage.ReadOnly = true;
                txtMessage.Text = _cap + ": 화면을 골라 캡처\r\n" + _send + ": 연습용 대화방으로 보내기\r\n실제 대기열과 카카오톡은 그대로입니다";
                txtMessage.Font = fontRegular;
                txtMessage.BackColor = Ui.Win;
                txtMessage.ForeColor = Ui.Second;
                txtMessage.BorderStyle = BorderStyle.None;
                txtMessage.Location = new Point(15, 10);
                txtMessage.Size = new Size(260, 60);

                btnCapture = new Button();
                btnCapture.Text = "캡처";
                btnCapture.Font = fontBold;
                btnCapture.BackColor = Ui.Btn;
                btnCapture.ForeColor = Ui.Text;
                btnCapture.FlatStyle = FlatStyle.Flat;
                btnCapture.FlatAppearance.BorderSize = 0;
                btnCapture.Size = new Size(85, 45);
                btnCapture.Location = new Point(285, 15);
                btnCapture.Click += (s, e) => PerformMockCapture();

                btnSend = new Button();
                btnSend.Text = "보내기";
                btnSend.Font = fontBold;
                btnSend.BackColor = Ui.Accent;
                btnSend.ForeColor = Ui.AccentText;
                btnSend.FlatStyle = FlatStyle.Flat;
                btnSend.FlatAppearance.BorderSize = 0;
                btnSend.Size = new Size(85, 45);
                btnSend.Location = new Point(375, 15);
                btnSend.EnabledChanged += (s, e) => btnSend.BackColor = btnSend.Enabled ? Ui.Accent : Ui.Btn;
                btnSend.Enabled = false;   // 캡처를 하나라도 하면 켜진다
                btnSend.Click += (s, e) => PerformMockSend();

                inputPanel.Controls.Add(txtMessage);
                inputPanel.Controls.Add(btnCapture);
                inputPanel.Controls.Add(btnSend);
            }

            public void AddSystemMessage(string msg) {
                Label lbl = new Label();
                lbl.Text = msg;
                lbl.ForeColor = Ui.Second;
                lbl.Font = Ui.F(12);
                lbl.AutoSize = true;
                lbl.Margin = new Padding(0, 5, 0, 5);
                chatFlow.Controls.Add(lbl);
                chatFlow.ScrollControlIntoView(lbl);
            }

            private bool _sending; private Form _overlay;   // 단추와 단축키가 함께 본다
            public void PerformMockCapture() {
                if (_sending || (_overlay != null && !_overlay.IsDisposed)) return;
                try {
                    // 화면을 직접 캡처한다. 클립보드와 카카오톡은 건드리지 않는다
                    RegionCaptureOverlay overlay = new RegionCaptureOverlay(delegate (Bitmap shot) {
                        try {
                            if (shot == null) { AddSystemMessage("캡처를 취소했습니다. " + KeyObj(_cap) + " 다시 눌러 보세요."); return; }
                            Directory.CreateDirectory(SandboxDir);
                            string path = Path.Combine(SandboxDir, string.Format("mock_snip_{0}_{1}.png", DateTime.Now.Ticks, mockSnipIndex++));
                            using (shot) { shot.Save(path, System.Drawing.Imaging.ImageFormat.Png); }
                            _mockQueue.Add(path);
                            btnSend.Enabled = true;
                            AddSystemMessage("사진 " + _mockQueue.Count + "장을 모았습니다. " + KeyObj(_send) + " 누르면 보냅니다.");
                            if (Program.SoundEnabled) System.Media.SystemSounds.Asterisk.Play();
                        } catch (Exception ex) {
                            AddSystemMessage("캡처를 저장하지 못했습니다: " + ex.Message);
                        }
                    });
                    _overlay = overlay; overlay.Show();
                } catch (Exception ex) {
                    AddSystemMessage("캡처하지 못했습니다: " + ex.Message);
                }
            }

            // 보내는 흉내. 진행 막대를 채운 뒤 모은 사진을 연습용 대화방에 보여 준다
            public void PerformMockSend() {
                if (_sending || (_overlay != null && !_overlay.IsDisposed)) return;
                System.Collections.Generic.List<string> paths = new System.Collections.Generic.List<string>(_mockQueue);

                if (paths.Count == 0) {
                    AddSystemMessage("모은 사진이 없습니다. 먼저 " + KeyObj(_cap) + " 눌러 캡처하세요.");
                    return;
                }

                _sending = true;
                btnCapture.Enabled = false;
                btnSend.Enabled = false;
                mockProgress.Visible = true;
                mockProgress.Value = 0;

                Thread t = new Thread(new ThreadStart(delegate {
                    try {
                        for (int i = 1; i <= 4; i++) {
                            int progressVal = i * 25;   // 아래 람다가 이 값을 붙잡도록 안에서 선언한다
                            int step = i;
                            System.Threading.Thread.Sleep(200);
                            
                            if (this.IsDisposed || !this.IsHandleCreated) return;
                            this.BeginInvoke((Action)delegate {
                                if (this.IsDisposed) return;
                                mockProgress.Value = Math.Min(100, Math.Max(0, progressVal));
                                titleLabel.Text = step < 4 ? "사진 " + paths.Count + "장 보내는 중" : "사진 " + paths.Count + "장 전송 완료";
                            });
                        }

                        System.Threading.Thread.Sleep(300);

                        if (this.IsDisposed || !this.IsHandleCreated) return;
                        this.BeginInvoke((Action)delegate {
                            if (this.IsDisposed) return;
                            _sending = false;
                            titleLabel.Text = "연습용 대화방";
                            mockProgress.Visible = false;

                            foreach (string p in paths) {
                                AddChatImageBubble(p);
                            }

                            _mockQueue.Clear();   // 연습용 대기열만 비운다

                            if (Program.SoundEnabled) {
                                System.Media.SystemSounds.Beep.Play();
                            }

                            AddSystemMessage("사진 " + paths.Count + "장을 보냈습니다. 연습이 끝났습니다.");
                            AddSystemMessage(DashHotkey == 0 ? "모은 사진은 트레이 아이콘을 눌러 확인할 수 있습니다." : "대화방이나 브라우저에서 " + KeyObj(DashboardKeyName()) + " 누르면 모은 사진을 확인할 수 있습니다.");

                            btnCapture.Enabled = true;
                            btnSend.Enabled = false;
                        });
                    } catch {
                        // 도중에 창을 닫아도 오류가 나지 않게
                    }
                }));
                t.IsBackground = true;
                t.Start();
            }

            // 연습용 대화방에 보낸 사진 한 장을 말풍선으로 붙인다
            private void AddChatImageBubble(string path) {
                try {
                    Panel bubble = new Panel();
                    bubble.Width = 320;
                    bubble.Height = 120;
                    bubble.BackColor = Ui.Win;
                    bubble.Padding = new Padding(8);
                    bubble.Margin = new Padding(5);

                    PictureBox pb = new PictureBox();
                    pb.Width = 100;
                    pb.Height = 100;
                    pb.SizeMode = PictureBoxSizeMode.Zoom;
                    pb.Location = new Point(8, 8);
                    
                    byte[] bytes = File.ReadAllBytes(path);
                    using (MemoryStream ms = new MemoryStream(bytes))
                    using (Image img = Image.FromStream(ms)) {
                        pb.Image = new Bitmap(img);
                    }

                    Label lbl = new Label();
                    lbl.Text = "연습으로 보낸 사진\n" + DateTime.Now.ToString("HH:mm:ss");
                    lbl.ForeColor = Ui.Text;
                    lbl.Font = Ui.F(12);
                    lbl.Location = new Point(120, 15);
                    lbl.Size = new Size(180, 80);

                    bubble.Controls.Add(pb);
                    bubble.Controls.Add(lbl);
                    bubble.Scale(new SizeF(Ui.Scale, Ui.Scale));
                    chatFlow.Controls.Add(bubble);
                    chatFlow.ScrollControlIntoView(bubble);
                } catch (Exception ex) {
                    AddSystemMessage("사진을 표시하지 못했습니다: " + ex.Message);
                }
            }
            protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
                if (keyData == Keys.Escape) {
                    this.Close();
                    return true;
                }
                return base.ProcessCmdKey(ref msg, keyData);
            }
            protected override void Dispose(bool disposing) {
                if (disposing) {
                    
                    try {
                        if (chatFlow != null) {
                            foreach (Control c in chatFlow.Controls) {
                                foreach (Control inner in c.Controls) {
                                    PictureBox pb = inner as PictureBox;
                                    if (pb != null && pb.Image != null) {
                                        pb.Image.Dispose();
                                        pb.Image = null;
                                    }
                                }
                            }
                        }
                    } catch { }
                }
                base.Dispose(disposing);
            }
        }

        // 화면에서 영역을 끌어 고르는 창(연습 모드 전용)
        public class RegionCaptureOverlay : Form {
            private Point _start;
            private Rectangle _sel = Rectangle.Empty;
            private bool _dragging = false;
            private readonly Action<Bitmap> _onCaptured;   // null = 취소. 받은 쪽이 그림을 Dispose한다

            public RegionCaptureOverlay(Action<Bitmap> onCaptured) {
                _onCaptured = onCaptured;
                this.FormBorderStyle = FormBorderStyle.None;
                this.StartPosition = FormStartPosition.Manual;
                this.Bounds = SystemInformation.VirtualScreen;   // 모든 모니터
                this.BackColor = Color.Black;
                this.Opacity = 0.35;
                this.TopMost = true;
                this.ShowInTaskbar = false;
                this.Cursor = Cursors.Cross;
                this.DoubleBuffered = true;
                this.KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Cancel(); };
            }

            protected override void OnMouseDown(MouseEventArgs e) {
                base.OnMouseDown(e);
                if (e.Button == MouseButtons.Left) {
                    _dragging = true; _start = e.Location;
                    _sel = new Rectangle(e.Location, Size.Empty); this.Invalidate();
                }
            }
            protected override void OnMouseMove(MouseEventArgs e) {
                base.OnMouseMove(e);
                if (!_dragging) return;
                int x = Math.Min(_start.X, e.X), y = Math.Min(_start.Y, e.Y);
                _sel = new Rectangle(x, y, Math.Abs(e.X - _start.X), Math.Abs(e.Y - _start.Y));
                this.Invalidate();
            }
            protected override void OnMouseUp(MouseEventArgs e) {
                base.OnMouseUp(e);
                if (!_dragging) return;
                _dragging = false;
                if (_sel.Width < 5 || _sel.Height < 5) { Cancel(); return; }

                Rectangle vs = SystemInformation.VirtualScreen;
                Rectangle screenRect = new Rectangle(vs.X + _sel.X, vs.Y + _sel.Y, _sel.Width, _sel.Height);

                this.Visible = false;   // 가림막이 찍히지 않게
                Application.DoEvents();
                System.Threading.Thread.Sleep(80);   // 화면에서 사라질 때까지

                Bitmap shot = null;
                try {
                    shot = new Bitmap(screenRect.Width, screenRect.Height, PixelFormat.Format32bppArgb);
                    using (Graphics g = Graphics.FromImage(shot)) {
                        g.CopyFromScreen(screenRect.Location, Point.Empty, screenRect.Size);
                    }
                } catch { if (shot != null) { shot.Dispose(); shot = null; } }

                if (_onCaptured != null) _onCaptured(shot);
                this.Close();
            }
            private void Cancel() { if (_onCaptured != null) _onCaptured(null); this.Close(); }

            protected override void OnPaint(PaintEventArgs e) {
                base.OnPaint(e);
                if (_sel.Width > 0 && _sel.Height > 0)
                    using (Pen p = new Pen(Color.FromArgb(254, 229, 0), 2f))
                        e.Graphics.DrawRectangle(p, _sel);
            }
        }

        #endregion

        #region 24 로그와 오류 기록
        // 역할: 로그 파일과 비정상 종료 덤프.
        // 주의: 훅에서는 Log 대신 HotKeyForm.LogSoon을 쓴다.

        public static void Log(string message) {
            try {
                lock (_logLock) {
                    if ((DateTime.Now - _lastLogRotateCheck).TotalSeconds >= 60) {
                        _lastLogRotateCheck = DateTime.Now;
                        RotateLogIfNeeded();
                    }
                    string msg = string.Format("[{0}] {1}\r\n", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), message);
                    File.AppendAllText(_logPath, msg);
                }
            } catch { }
        }

        private static void RotateLogIfNeeded() {
            try {
                FileInfo fi = new FileInfo(_logPath);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024) {
                    for (int i = 3; i >= 1; i--) {
                        string from = i == 1 ? _logPath : _logPath + "." + (i - 1);
                        string to = _logPath + "." + i;
                        if (i == 3 && File.Exists(to)) File.Delete(to);
                        if (File.Exists(from)) File.Move(from, to);
                    }
                }
            } catch { }
        }

        private static void WriteCrashDump(IntPtr hProc, uint pid) {
            try {
                string dir = Path.Combine(_appDataDir, "crash_dumps");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                try {
                    var files = new DirectoryInfo(dir).GetFiles("*.dmp");
                    Array.Sort(files, (a, b) => b.CreationTime.CompareTo(a.CreationTime));
                    for (int i = 5; i < files.Length; i++) try { files[i].Delete(); } catch { }
                } catch { }

                string path = Path.Combine(dir, string.Format("crash_{0}.dmp", DateTime.Now.ToString("yyyyMMdd_HHmmss")));
                bool dumpOk;
                using (FileStream fs = new FileStream(path, FileMode.Create)) {
                    dumpOk = MiniDumpWriteDump(hProc, pid, fs.SafeFileHandle.DangerousGetHandle(), 0x05, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (dumpOk) Log("CrashDump: Saved to " + path);
                    else Log("CrashDump FAILED (err=" + Marshal.GetLastWin32Error() + ")");
                }
                // 덤프를 만들지 못하면 빈 파일을 지운다. 최신 5개만 남기므로 쓸 수 있는 덤프가 밀려난다
                if (!dumpOk) { try { File.Delete(path); } catch { } }
            } catch (Exception ex) { Log("CrashDump Error: " + ex.Message); }
        }

        #endregion

        #region 25 Windows 함수와 구조체 선언
        // 역할: Windows 함수, 구조체, 상수.
        // 주의: 구조체의 필드 순서와 크기는 Windows가 정한 것이다.

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] INPUT[] pInputs, int cbSize);

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT { public uint type; public InputUnion U; }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion { 
            [FieldOffset(0)] public MOUSEINPUT mi; 
            [FieldOffset(0)] public KEYBDINPUT ki; 
            [FieldOffset(0)] public HARDWAREINPUT hi; 
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct HARDWAREINPUT { public uint uMsg; public ushort wParamL; public ushort wParamH; }
        public const uint INPUT_KEYBOARD = 1;
        public const uint KEYEVENTF_SCANCODE = 0x0008;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)] public static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)] public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)] public static extern IntPtr GetModuleHandle(string lpModuleName);
        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)] public struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr dwExtraInfo; }
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, string lParam, uint flags, uint ms, out IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint flags, uint ms, out IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam, uint flags, uint ms, out IntPtr result);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] public static extern bool DestroyIcon(IntPtr handle);
        [DllImport("kernel32.dll")] public static extern bool IsWow64Process(IntPtr hProcess, out bool isWow64);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);
        private enum ProcBits { Wow64, Native64, Unknown }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct GUITHREADINFO {
            public int cbSize;
            public int flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public RECT rcCaret;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr CopyImage(IntPtr hImage, uint uType, int cxDesired, int cyDesired, uint fuFlags);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr hObject);
        public const uint IMAGE_BITMAP = 0;
        public const uint LR_CREATEDIBSECTION = 0x00002000;

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAP { public int bmType; public int bmWidth; public int bmHeight; public int bmWidthBytes; public ushort bmPlanes; public ushort bmBitsPixel; public IntPtr bmBits; }
        [DllImport("gdi32.dll")] public static extern int GetObject(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);
        [DllImport("user32.dll")] public static extern bool OpenClipboard(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool CloseClipboard();
        [DllImport("user32.dll")] public static extern bool EmptyClipboard();
        [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();   // 클립보드가 바뀔 때마다 늘어나는 번호
        [DllImport("user32.dll")] public static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll")] public static extern IntPtr GetClipboardData(uint format);
        [DllImport("kernel32.dll")] public static extern IntPtr GlobalLock(IntPtr hMem);
        [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool GlobalUnlock(IntPtr hMem);
        [DllImport("kernel32.dll")] public static extern UIntPtr GlobalSize(IntPtr hMem);
        [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] public static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);
        [DllImport("gdiplus.dll")] public static extern void GdiplusShutdown(IntPtr token);
        [DllImport("gdiplus.dll")] public static extern int GdipCreateBitmapFromHBITMAP(IntPtr hbm, IntPtr hpal, out IntPtr bitmap);
        [DllImport("gdiplus.dll")] public static extern int GdipDisposeImage(IntPtr image);

        [StructLayout(LayoutKind.Sequential)] 
        public struct GdiplusStartupInput { 
            public uint GdiplusVersion; 
            public IntPtr DebugEventCallback; 
            public int SuppressBackgroundThread; 
            public int SuppressExternalCodecs; 
            public static GdiplusStartupInput Default() { GdiplusStartupInput inP = new GdiplusStartupInput(); inP.GdiplusVersion = 1; return inP; } 
        }

        private const uint MOD_ALT = 1, MOD_CTRL = 2, MOD_SHIFT = 4, MOD_NOREPEAT = 0x4000;   // 설정 파일에도 이 값으로 적는다
        private const uint CF_BITMAP = 2, CF_DIB = 8, CF_HDROP = 15;   // 클립보드 형식
        private const uint WM_COMMAND = 0x0111, GW_OWNER = 4;
        private const int IDOK = 1, IDCANCEL = 2, WM_HOTKEY = 0x0312, WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
        public const uint WM_SETTEXT = 0x000C;
        public const uint WM_GETTEXT = 0x000D;
        public const uint WM_GETTEXTLENGTH = 0x000E;
        public const uint WM_SETFOCUS = 0x0007;
        public const byte VK_LCONTROL = 0xA2;
        public const byte VK_T = 0x54;
        public const byte VK_SPACE = 0x20;
        public const byte VK_BACK = 0x08;
        public const byte VK_RETURN = 0x0D;

        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);
        [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref uint pvParam, uint fWinIni);
        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)] private static extern bool SystemParametersInfoValue(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);   // SET은 값 자체를 넘긴다(주소를 넘기면 잠금값이 망가짐)
        public const uint SPI_GETFOREGROUNDLOCKTIMEOUT = 0x2000;
        public const uint SPI_SETFOREGROUNDLOCKTIMEOUT = 0x2001;
        [DllImport("dbghelp.dll", SetLastError = true)] public static extern bool MiniDumpWriteDump(IntPtr hProcess, uint processId, IntPtr hFile, uint dumpType, IntPtr exParam, IntPtr userStream, IntPtr callback);
        [DllImport("user32.dll")] public static extern int GetGuiResources(IntPtr hProcess, int uiFlags);

        // 스크린샷 폴더의 위치. 캡처마다 새 파일이 생겨 클립보드에 남은 앞 사진과 헷갈리지 않는다. "시간 초과"로 놓친 26건도 이 폴더에는 파일이 있었다
        [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr hDlg, int id);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

        #endregion
    }
}
