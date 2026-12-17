using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.ApplicationModel.Activation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace AgentShareBridge
{
    /// <summary>一次分享收到的内容：落地目录 + 文件清单 + 原始文本</summary>
    public sealed class SharePayload
    {
        public string Dir { get; }
        public List<string> Files { get; }
        public string? Text { get; }
        public string? Error { get; }

        public SharePayload(string dir, List<string> files, string? text)
        {
            Dir = dir;
            Files = files;
            Text = text;
        }

        private SharePayload(string error)
        {
            Dir = "";
            Files = new List<string>();
            Error = error;
        }

        public static SharePayload Failed(string message) => new SharePayload(message);
    }

    public partial class App : Application
    {
        private Window? _window;

        public App()
        {
            InitializeComponent();
            // 中文长文本写文件时统一用 UTF-8 BOM，保证 PowerShell 5.1 读 prompt.txt 不乱码
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            UnhandledException += (s, e) =>
            {
                try
                {
                    // 写到用户目录而非 Temp（MSIX 打包进程的 AppData/Temp 可能被虚拟化）
                    string dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        "AgentShares");
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(
                        Path.Combine(dir, "crash.log"),
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n{e.Exception}\n",
                        new UTF8Encoding(false));
                }
                catch { }
            };
        }

        /// <summary>用同一个 exe 另起一个**普通桌面进程**（不是 ShareTarget 激活进程）显示主窗口。
        /// 打包激活进程只负责落盘与收尾，随即 ReportCompleted/ReportError 退出，
        /// 使主窗口脱离 Share Host 对分享目标进程的生命周期管理。</summary>
        private static void StartUiProcess(string? dir, string? error)
        {
            try
            {
                string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName!;
                string args = dir != null
                    ? $"--share-dir \"{dir}\""
                    : $"--share-error \"{(error ?? "").Replace('"', '\'')}\"";
                var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe)!,
                };
                System.Diagnostics.Process.Start(psi);
            }
            catch { /* 窗口进程没起来也不中断本进程的收尾 */ }
        }

        protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            var activatedArgs = AppInstance.GetCurrent().GetActivatedEventArgs();

            if (activatedArgs.Kind == ExtendedActivationKind.ShareTarget &&
                activatedArgs.Data is ShareTargetActivatedEventArgs shareArgs)
            {
                var op = shareArgs.ShareOperation;
                try
                {
                    // 本进程是 ShareTarget 激活进程，只负责把分享内容落盘，随后立即收尾退出；
                    // 主窗口交给独立的桌面进程（StartUiProcess），不再受 Share Host 的生命周期约束。
                    var payload = await CollectPayloadAsync(op.Data);
                    StartUiProcess(payload.Dir, null);
                    op.ReportCompleted();
                    // WinUI 3 在没有窗口时，OnLaunched 返回并不会让进程退出，必须显式退出；
                    // 否则本进程会继续存活，直到 Share Host 在 ReportCompleted 后约 10 秒回收它
                    Environment.Exit(0);
                }
                catch (Exception ex)
                {
                    StartUiProcess(null, ex.Message);
                    try { op.ReportError(ex.Message); }
                    catch { /* 向分享源上报失败也不影响本进程退出 */ }
                    Environment.Exit(0);
                }
                return;
            }

            // 解耦入口：普通桌面进程收到落盘目录 / 错误信息，显示主窗口
            var argv = Environment.GetCommandLineArgs();
            int shareIdx = Array.IndexOf(argv, "--share-dir");
            if (shareIdx >= 0 && shareIdx + 1 < argv.Length && Directory.Exists(argv[shareIdx + 1]))
            {
                string dir = Path.GetFullPath(argv[shareIdx + 1]);
                _window = new MainWindow(new SharePayload(dir,
                    Directory.GetFiles(dir, "*", SearchOption.AllDirectories).ToList(), null));
                _window.Activate();
                // 顺带清理过期分享目录：放在窗口进程里做——激活进程收尾即退出，留给它做永远执行不到
                _ = Task.Run(CleanupOldShares);
                return;
            }
            int errIdx = Array.IndexOf(argv, "--share-error");
            if (errIdx >= 0 && errIdx + 1 < argv.Length)
            {
                _window = new MainWindow(SharePayload.Failed(argv[errIdx + 1]));
                _window.Activate();
                return;
            }

            // 调试入口：--debug-payload <目录> 伪造一次分享，不开微信也能预览完整界面
            var cmd = Environment.GetCommandLineArgs();
            int idx = Array.IndexOf(cmd, "--debug-payload");
            if (idx >= 0 && idx + 1 < cmd.Length && Directory.Exists(cmd[idx + 1]))
            {
                string dir = Path.GetFullPath(cmd[idx + 1]);
                _window = new MainWindow(new SharePayload(dir,
                    Directory.GetFiles(dir, "*", SearchOption.AllDirectories).ToList(), null));
            }
            else
            {
                // 直接从开始菜单点开：显示说明页
                _window = new MainWindow(null);
            }
            _window.Activate();
        }

        /// <summary>把窗口拉到前台并置顶。分享源完成分享后可能再次抢焦点，
        /// 因此激活时执行一次，短暂延迟后再调整一次顶层顺序。</summary>
        internal static async void BringToFront(Window window)
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    if (window is MainWindow { KeepInitialTopmost: false })
                        break;
                    ForceForegroundAndTopmost(hwnd);
                    if (attempt < 3)
                        await Task.Delay(250);
                }

                if (window is MainWindow mainWindow)
                {
                    await Task.Delay(250);
                    ClearTopmost(mainWindow);
                }
            }
            catch { /* 前置失败不影响主流程 */ }
        }

        private static void ForceForegroundAndTopmost(IntPtr hwnd)
        {
            ShowWindow(hwnd, SW_SHOW);
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, Z_ORDER_FLAGS);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, Z_ORDER_FLAGS);
        }

        internal static void ClearTopmost(MainWindow window)
        {
            window.KeepInitialTopmost = false;
            try
            {
                // 非打包（loose exe）调试运行时 OverlappedPresenter 不支持该操作，会抛 ArgumentException
                if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                    presenter.IsAlwaysOnTop = false;
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, NO_ACTIVATE_FLAGS);
            }
            catch { /* 取消置顶失败不影响主流程 */ }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int x, int y, int cx, int cy, uint flags);

        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new(-2);
        private static readonly IntPtr HWND_TOP = IntPtr.Zero;
        private const uint Z_ORDER_FLAGS = 0x0001 | 0x0002 | 0x0040;
        private const uint NO_ACTIVATE_FLAGS = 0x0001 | 0x0002 | 0x0010;
        private const int SW_SHOW = 5;

        /// <summary>删除 AgentShares 下超过保留天数的分享目录。
        /// 每次分享窗口进程启动时调用——这个目录只在转发时增长，所以"use 时清理"等于定期清理。</summary>
        private static void CleanupOldShares()
        {
            const int retentionDays = 7;
            try
            {
                string root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AgentShares");
                if (!Directory.Exists(root)) return;

                var cutoff = DateTime.Now.AddDays(-retentionDays);
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    try
                    {
                        // 目录名是 yyyyMMdd_HHmmss，按名字解析时间，比 LastWriteTime 可靠
                        string name = Path.GetFileName(dir);
                        bool expired = DateTime.TryParseExact(name, "yyyyMMdd_HHmmss",
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out var t)
                            ? t < cutoff
                            : Directory.GetLastWriteTime(dir) < cutoff; // 非本应用建的目录按修改时间兜底
                        if (expired)
                            Directory.Delete(dir, recursive: true);
                    }
                    catch { /* 单个目录被占用就跳过，下次再清 */ }
                }
            }
            catch { /* 清理失败不影响主流程 */ }
        }

        /// <summary>把分享内容（文本 / 文件 / zip）落地到用户目录下的时间戳目录。
        /// 注意不能用 LocalApplicationData：MSIX 打包进程的 AppData 写入会被虚拟化到
        /// Packages\...\LocalCache 下，非打包的 agent CLI 进程根本看不到那个路径。</summary>
        private static async Task<SharePayload> CollectPayloadAsync(DataPackageView view)
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AgentShares", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            Directory.CreateDirectory(dir);

            var files = new List<string>();
            string? text = null;
            bool hasUsableContent = false;

            if (view.Contains(StandardDataFormats.StorageItems))
            {
                var items = await view.GetStorageItemsAsync();
                foreach (var file in items.OfType<StorageFile>())
                {
                    string dest = GetUniquePath(dir, SanitizeName(file.Name));
                    using (var ras = await file.OpenAsync(FileAccessMode.Read))
                    using (var src = ras.AsStreamForRead())
                    using (var dst = File.Create(dest))
                    {
                        await src.CopyToAsync(dst);
                    }
                    files.Add(dest);

                    // 微信转发聊天记录是打包成 zip 的，自动解压并把有效内容文件加入清单
                    if (Path.GetExtension(dest).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            string extractDir = Path.Combine(dir,
                                Path.GetFileNameWithoutExtension(dest) + "_extracted");
                            var extracted = ExtractZipContents(dest, extractDir);
                            files.AddRange(extracted);
                            hasUsableContent |= extracted.Count > 0;
                        }
                        catch
                        {
                            // 解压失败不影响主流程，zip 本体已在清单里
                            hasUsableContent = true;
                        }
                    }
                    else
                    {
                        hasUsableContent = true;
                    }
                }
            }

            if (view.Contains(StandardDataFormats.Html))
            {
                // 微信转发图片可能把图片引用藏在 HTML 里（<img src=...>），完整落地供排查/使用。
                // GetHtmlFormatAsync 返回 CF_HTML 封装文本（Version:0.9 头 + StartFragment 偏移），
                // 按偏移截取真正的片段，其余头信息对 agent 无意义。
                try
                {
                    string htmlRaw = await view.GetHtmlFormatAsync();
                    string fragment = ExtractHtmlFragment(htmlRaw);
                    if (!string.IsNullOrWhiteSpace(fragment))
                    {
                        string htmlPath = Path.Combine(dir, "content.html");
                        await File.WriteAllTextAsync(htmlPath, fragment, new UTF8Encoding(true));
                        files.Add(htmlPath);
                        hasUsableContent = true;
                    }
                }
                catch { /* HTML 读不出不影响其它格式 */ }
            }

            if (view.Contains(StandardDataFormats.Text))
            {
                text = await view.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    string txtPath = Path.Combine(dir, "chat.txt");
                    await File.WriteAllTextAsync(txtPath, text, new UTF8Encoding(true));
                    files.Add(txtPath);
                    hasUsableContent = true;
                }
            }

            bool isWeixinPlaceholderOnlyShare = IsWeixinPlaceholderOnlyShare(view, text);

            // 诊断：记录分享源实际提供的格式与落地结果——转发行为异常时看这个文件
            // 就能知道微信到底给了什么格式（StorageItems/Text/Bitmap/其它）
            try
            {
                var meta = new
                {
                    time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    // 分享源身份：实锤这次分享是哪个应用发的
                    sourceApp = view.Properties?.ApplicationName,
                    sourcePackageFamily = view.Properties?.PackageFamilyName,
                    shareTitle = view.Properties?.Title,
                    shareDescription = view.Properties?.Description,
                    offeredFormats = view.AvailableFormats.ToList(),
                    containsStorageItems = view.Contains(StandardDataFormats.StorageItems),
                    containsText = view.Contains(StandardDataFormats.Text),
                    containsBitmap = view.Contains(StandardDataFormats.Bitmap),
                    containsHtml = view.Contains(StandardDataFormats.Html),
                    containsUri = view.Contains(StandardDataFormats.Uri),
                    containsWebLink = view.Contains(StandardDataFormats.WebLink),
                    isWeixinPlaceholderOnlyShare,
                    hasUsableContent,
                    landedFiles = files,
                };
                File.WriteAllText(Path.Combine(dir, "meta.json"),
                    JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }),
                    new UTF8Encoding(true));
            }
            catch { /* 诊断失败不影响主流程 */ }

            if (isWeixinPlaceholderOnlyShare)
            {
                throw new InvalidDataException(
                    "微信没有传递图片或文件，只发送了示例占位文本，无法转发给 Agent。\n" +
                    "请多选包含图片的聊天记录后转发，或先保存图片再从资源管理器分享。\n" +
                    $"原始分享记录：{dir}");
            }

            if (!hasUsableContent)
            {
                throw new InvalidDataException(
                    "本次没有可转发的有效聊天文字或附件。\n" +
                    "原始 ZIP 和诊断记录已保留，可打开目录检查。\n" +
                    $"原始分享记录：{dir}");
            }

            return new SharePayload(dir, files, text);
        }

        private static bool IsWeixinPlaceholderOnlyShare(DataPackageView view, string? text) =>
            !view.Contains(StandardDataFormats.StorageItems) &&
            !view.Contains(StandardDataFormats.Bitmap) &&
            string.Equals(view.Properties?.Title, "Win32 TransferTarget sample", StringComparison.Ordinal) &&
            string.Equals(view.Properties?.Description, "Shared via TransferTargetWatcher", StringComparison.Ordinal) &&
            string.Equals(text, "Hello from a Win32 app using TransferTarget.", StringComparison.Ordinal);

        private static List<string> ExtractZipContents(string zipPath, string extractDir)
        {
            Directory.CreateDirectory(extractDir);
            using var archive = ZipFile.OpenRead(zipPath);
            var chatEntry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.Replace('\\', '/'), "聊天记录.txt", StringComparison.OrdinalIgnoreCase));
            bool skipChatEntry = chatEntry != null &&
                IsRedundantChatIndex(ReadZipEntryText(chatEntry));
            string extractRoot = Path.GetFullPath(extractDir) + Path.DirectorySeparatorChar;

            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) || (skipChatEntry && entry == chatEntry))
                    continue;

                string destinationPath = Path.GetFullPath(Path.Combine(extractRoot, entry.FullName));
                if (!destinationPath.StartsWith(extractRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("压缩包包含越界路径");

                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                entry.ExtractToFile(destinationPath, overwrite: true);
            }

            return Directory.GetFiles(extractDir, "*", SearchOption.AllDirectories).ToList();
        }

        private static string ReadZipEntryText(ZipArchiveEntry entry)
        {
            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        private static bool IsRedundantChatIndex(string text)
        {
            var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .ToArray();
            if (lines.Length == 0) return true;

            bool hasAttachment = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                // 多附件导出时，附件索引/时间也会带行首发送人符号（如 ·[文件] xxx）
                if (Regex.IsMatch(line, @"^·?\s*\[(图片|文件|视频)\]"))
                {
                    hasAttachment = true;
                    continue;
                }
                if (Regex.IsMatch(line, @"^·?\s*\d{4}年\d{1,2}月\d{1,2}日\s+\d{1,2}:\d{2}(?::\d{2})?$"))
                    continue;
                if (i == 0 && line.StartsWith('·'))
                    continue;
                return false;
            }
            return hasAttachment;
        }

        /// <summary>从 CF_HTML 封装文本里截取真正的 HTML 片段。
        /// 头里有 "StartHTML:xxx / EndHTML:xxx / StartFragment:xxx / EndFragment:xxx"
        /// 字节偏移，按偏移取片段；解析失败就原样返回。</summary>
        private static string ExtractHtmlFragment(string raw)
        {
            try
            {
                int start = raw.IndexOf("StartFragment:", StringComparison.Ordinal);
                int end = raw.IndexOf("EndFragment:", StringComparison.Ordinal);
                if (start < 0 || end < 0) return raw;
                string startLine = raw[start..raw.IndexOf('\n', start)];
                string endLine = raw[end..raw.IndexOf('\n', end)];
                int startPos = int.Parse(startLine.Split(':')[1].Trim());
                int endPos = int.Parse(endLine.Split(':')[1].Trim());
                // CF_HTML 的偏移是字节偏移；ASCII 头之后中文按 UTF-8 字节数算，
                // 直接用字节数组截取再解码最稳
                var bytes = new UTF8Encoding(false).GetBytes(raw);
                if (endPos > bytes.Length) endPos = bytes.Length;
                if (startPos < 0 || startPos >= endPos) return raw;
                return new UTF8Encoding(false).GetString(bytes, startPos, endPos - startPos);
            }
            catch { return raw; }
        }

        private static string SanitizeName(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "share.bin" : name;
        }

        private static string GetUniquePath(string dir, string name)
        {
            string path = Path.Combine(dir, name);
            if (!File.Exists(path)) return path;
            string stem = Path.GetFileNameWithoutExtension(name);
            string ext = Path.GetExtension(name);
            for (int i = 1; ; i++)
            {
                path = Path.Combine(dir, $"{stem}_{i}{ext}");
                if (!File.Exists(path)) return path;
            }
        }
    }
}
