using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Graphics;

namespace AgentShareBridge
{
    public sealed partial class MainWindow : Window
    {
        // {files} 是逐行相对路径清单（zip 解压出来的文件在 _extracted 子目录里，
        // 只给文件名 agent 找不到真实位置）
        private const string DefaultChatPrompt =
            "以下是我从微信转发的聊天记录，已保存到目录 {dir}。\n" +
            "文件清单（相对于该目录）：\n{files}\n" +
            "请先阅读这些文件，总结聊天要点，并列出其中需要我处理的事项。";

        private const string DefaultFilesPrompt =
            "以下是我从微信转发的文件，已保存到目录 {dir}。\n" +
            "文件清单（相对于该目录）：\n{files}\n" +
            "请先查看这些文件，概括内容，并列出建议的处理方式。";

        private const double WindowWidthDip = 660;

        // 配置放用户目录（打包进程不能写 AppData，会被虚拟化）
        private static readonly string ConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".agent-share-bridge.json");

        // opencode 模型列表缓存，同理由放用户目录
        private static readonly string ModelCachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".agent-share-bridge-models.json");

        private static readonly string UserProfile =
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        private readonly SharePayload? _payload;

        /// <summary>窗口已关闭：延迟执行的 ResizeToFit 不能再访问 AppWindow</summary>
        private bool _closed;

        internal bool KeepInitialTopmost { get; set; } = true;

        /// <summary>文件列表的复选框（Tag = 完整路径）</summary>
        private readonly List<Microsoft.UI.Xaml.Controls.CheckBox> _fileChecks = new();

        /// <summary>勾选的文件完整路径</summary>
        private List<string> SelectedFiles =>
            _fileChecks.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();

        private sealed class BridgeConfig
        {
            public string? LastWorkDir { get; set; }
            public string? LastAgent { get; set; }
            public string? LastModel { get; set; }
            public string? LastModelOpenCode { get; set; }
            public List<string>? RecentDirs { get; set; }
            public bool? LastOpenTui { get; set; }
            public bool? LastAutoApprove { get; set; }
        }

        /// <summary>opencode 模型列表磁盘缓存：开窗瞬时填充，后台拉到最新再比对更新</summary>
        private sealed class ModelCache
        {
            public string? DefaultAlias { get; set; }
            public List<CachedModel>? Models { get; set; }
            /// <summary>写入缓存时的 service 实例 id；service 重启后 id 会变，
            /// 不一致说明缓存来自旧实例，需要按冷启动路径重新收敛</summary>
            public string? ServiceId { get; set; }
        }

        private sealed class CachedModel
        {
            public string ProviderId { get; set; } = "";
            public string ModelId { get; set; } = "";
            public string Name { get; set; } = "";
        }

        private BridgeConfig? _config;

        /// <summary>模型下拉框条目：Alias 为 null 表示跟随默认模型</summary>
        private sealed class ModelItem
        {
            public string? Alias { get; set; }
            public string Label { get; set; } = "";
            /// <summary>占位项（「正在连接…」「无匹配」等），不可点选</summary>
            public bool IsPlaceholder { get; set; }
            public override string ToString() => Label;
        }

        /// <summary>会话下拉框条目：Id 为 null 表示新会话</summary>
        private sealed class SessionItem
        {
            public string? Id { get; set; }
            public string Label { get; set; } = "";
            /// <summary>未截断、无时间后缀的原始标题，供搜索匹配</summary>
            public string Title { get; set; } = "";
            /// <summary>占位项（「正在加载…」等），不可点选</summary>
            public bool IsPlaceholder { get; set; }
            public long UpdatedAt { get; set; }
            /// <summary>agent 正在执行中（v2 API 的 busy &gt; idle）</summary>
            public bool Busy { get; set; }
            // 列表项状态图标：运行中 busy / 空闲 idle；新会话、加载占位项无 Id，不显示图标
            public Microsoft.UI.Xaml.Media.ImageSource? StatusIcon =>
                Id == null ? null : LoadIcon(Busy ? "busy" : "idle");
            public Visibility StatusIconVisibility =>
                StatusIcon == null ? Visibility.Collapsed : Visibility.Visible;
            public override string ToString() => Label;
        }

        /// <summary>无分享内容（或接收失败）时，只留卡片 1 显示说明，其余卡片整片折叠</summary>
        private void ShowStandaloneMessage(string message)
        {
            ShareContentPanel.Visibility = Visibility.Collapsed;
            Card2.Visibility = Visibility.Collapsed;
            Card3.Visibility = Visibility.Collapsed;
            UsageText.Text = message;
            UsageText.Visibility = Visibility.Visible;
        }

        public MainWindow(SharePayload? payload)
        {
            InitializeComponent();
            _payload = payload;

            // 纯色窗口底（用户明确不要 Mica/渐变）；卡片用自定义刷色拉开层次
            // 内容延伸到标题栏：标题栏与内容同底同色
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TitleBarRow);

            // 卡片投影：ThemeShadow 挂在每个卡片背后的 host 上，卡片本体抬起
            var cardShadow = new Microsoft.UI.Xaml.Media.ThemeShadow();
            Card1ShadowHost.Shadow = cardShadow;
            Card2ShadowHost.Shadow = cardShadow;
            Card3ShadowHost.Shadow = cardShadow;
            Card1.Translation = new Vector3(0, 0, 24);
            Card2.Translation = new Vector3(0, 0, 24);
            Card3.Translation = new Vector3(0, 0, 24);

            // 标题栏 / 任务栏 / Alt+Tab 图标（SetIcon 只认 .ico，相对路径按包安装目录解析）
            AppWindow.SetIcon(@"Assets\app.ico");

            // 禁止拉伸；实际尺寸等加载后按内容测量值 × DPI 缩放系数设置
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsAlwaysOnTop = true;
            }
            Root.Loaded += Root_Loaded;
            Activated += MainWindow_Activated;
            // Root_Loaded 里有延迟调用的 ResizeToFit，窗口可能在延迟期间已关闭
            Closed += (s, e) => _closed = true;

            var config = LoadConfig();
            _config = config;

            if (payload == null)
            {
                // 直接启动（非分享激活）：只显示用法说明
                ShowStandaloneMessage(
                    "这是一个分享桥应用，不需要直接打开。\n\n" +
                    "用法：\n" +
                    "1. 微信电脑版中多选聊天记录 → 转发 → 转发到其他应用 → 选择「转发到 AI Agent」\n" +
                    "2. 或在资源管理器里右键文件 → 分享 → 选择本应用\n\n" +
                    "收到的内容会存到 %USERPROFILE%\\AgentShares\\ 下，" +
                    "然后由你选择的 Agent（Kimi Code / OpenCode）处理。");
                return;
            }

            if (payload.Error != null)
            {
                ShowStandaloneMessage("接收分享内容失败\n\n" + payload.Error);
                return;
            }

            SummaryText.Text = payload.Dir;
            // 文件列表带复选框：未勾选的不会进入 {files}（转发和复制都生效）
            // zip 解压成功过的话，zip 本体默认不勾选（内容已在解压出来的文件里）
            // 显示相对路径而非纯文件名：解压出来的文件在 _extracted 子目录里，纯文件名看不出位置
            foreach (var f in payload.Files)
            {
                bool isExtractedZip =
                    Path.GetExtension(f).Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
                    payload.Files.Any(x => x.StartsWith(
                        Path.Combine(Path.GetDirectoryName(f)!,
                            Path.GetFileNameWithoutExtension(f) + "_extracted"),
                        StringComparison.OrdinalIgnoreCase));
                // 行布局：图标 + 相对路径（省略截断） + 大小右对齐；未勾选整行变淡
                var rowGrid = new Grid();
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var iconImage = MakeIcon(IconNameForFile(f));
                iconImage.Margin = new Thickness(0, 0, 6, 0);
                var pathText = new Microsoft.UI.Xaml.Controls.TextBlock
                {
                    Text = Path.GetRelativePath(payload.Dir, f),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var sizeText = new Microsoft.UI.Xaml.Controls.TextBlock
                {
                    Text = FormatFileSize(GetFileSize(f)), FontSize = 12, Opacity = 0.65,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                Grid.SetColumn(pathText, 1);
                Grid.SetColumn(sizeText, 2);
                rowGrid.Children.Add(iconImage);
                rowGrid.Children.Add(pathText);
                rowGrid.Children.Add(sizeText);

                var cb = new Microsoft.UI.Xaml.Controls.CheckBox
                {
                    Content = rowGrid,
                    IsChecked = !isExtractedZip,
                    Tag = f,
                    FontSize = 12.5,
                    MinHeight = 30,
                    Padding = new Thickness(0, 2, 0, 2),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                rowGrid.Opacity = cb.IsChecked == true ? 1 : 0.45;
                cb.Checked += (s, e) => { rowGrid.Opacity = 1; UpdateSelectionSummary(); };
                cb.Unchecked += (s, e) => { rowGrid.Opacity = 0.45; UpdateSelectionSummary(); };
                _fileChecks.Add(cb);
                FileListPanel.Children.Add(cb);
            }
            UpdateSelectionSummary();

            bool hasChatContent = !string.IsNullOrWhiteSpace(payload.Text) || payload.Files.Any(f =>
                Path.GetFileName(f).Equals("chat.txt", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(f).Equals("聊天记录.txt", StringComparison.OrdinalIgnoreCase));
            PromptBox.Text = hasChatContent ? DefaultChatPrompt : DefaultFilesPrompt;

            // 回填上次选择的工作目录和 Agent；下拉项是最近用过的目录
            string initialDir = !string.IsNullOrWhiteSpace(config?.LastWorkDir) && Directory.Exists(config.LastWorkDir)
                ? config.LastWorkDir
                : payload.Dir;
            WorkDirBox.Items.Add(initialDir);
            foreach (var d in config?.RecentDirs ?? new List<string>())
                if (d != initialDir && Directory.Exists(d))
                    WorkDirBox.Items.Add(d);
            WorkDirBox.SelectedIndex = 0;
            WorkDirBox.Text = initialDir;
            bool lastIsOpencode = config?.LastAgent == "opencode";
            AgentOpenCodeItem.IsChecked = lastIsOpencode;
            AgentKimiItem.IsChecked = !lastIsOpencode;

            // 回填上次的发送选项（仅对 opencode 生效，kimi 走 CLI 老路径没有这两个开关）
            OpenTuiCheck.IsChecked = config?.LastOpenTui == true;
            AutoApproveCheck.IsChecked = config?.LastAutoApprove == true;
            UpdateOpenCodeOptionsEnabled();

            // 事件放在初始状态设置完之后挂，避免赋值时误触发
            // 工作目录是显式确认制：回车 / 点「加载」/ 从下拉选 才刷新会话列表，
            // 不用 LostFocus（点会话下拉时先弹出旧列表再被换掉，体验像卡死）
            WorkDirBox.KeyDown += (s, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Enter) PopulateSessions();
            };
            WorkDirBox.SelectionChanged += (s, e) => PopulateSessions();
            AgentKimiItem.Checked += (s, e) =>
            {
                if (AgentOpenCodeItem.IsChecked == true) return; // 初始化中间态
                UpdateOpenCodeOptionsEnabled();
                PopulateSessions();
                PopulateModels();
                UpdateSendSummary();
            };
            AgentOpenCodeItem.Checked += (s, e) =>
            {
                UpdateOpenCodeOptionsEnabled();
                PopulateSessions();
                PopulateModels();
                UpdateSendSummary();
            };
            OpenTuiCheck.Checked += (s, e) => UpdateSendSummary();
            OpenTuiCheck.Unchecked += (s, e) => UpdateSendSummary();
            AutoApproveCheck.Checked += (s, e) => UpdateSendSummary();
            AutoApproveCheck.Unchecked += (s, e) => UpdateSendSummary();
            PromptBox.TextChanged += (s, e) => RenderPreview();
            PopulateSessions();
            PopulateModels();
            RenderPreview();
            UpdateSendSummary();
        }

        /// <summary>「发送后弹窗」「自动批准」只对 opencode 的 API 通道有意义，
        /// kimi 分支走 CLI 拉终端，这两个选项置灰。</summary>
        private void UpdateOpenCodeOptionsEnabled()
        {
            bool isOpencode = AgentOpenCodeItem.IsChecked == true;
            OpenTuiCheck.IsEnabled = isOpencode;
            AutoApproveCheck.IsEnabled = isOpencode;
        }


        private void ApplyDir_Click(object sender, RoutedEventArgs e) => PopulateSessions();

        /// <summary>按内容实际高度自适应窗口（ResizeClient 用的是物理像素，要乘 DPI 缩放）。
        /// 宽度固定；高度上限取工作区 92%，超限后卡片区滚动、底栏固定。</summary>
        private async void Root_Loaded(object sender, RoutedEventArgs e)
        {
            // 首帧布局、异步会话/模型列表填充都会改变内容高度，分两次补测收敛
            ResizeToFit();
            await Task.Delay(500);
            ResizeToFit();
            await Task.Delay(1200);
            ResizeToFit();
        }

        private void ResizeToFit()
        {
            // 窗口已关闭时 AppWindow 为 null：Root_Loaded 的延迟调用可能晚于关窗
            if (_closed || Root.XamlRoot == null) return;
            double scale = Root.XamlRoot.RasterizationScale;
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            double maxDip = area.WorkArea.Height / scale * 0.92;

            // 逐段测量精确相加：卡片区是 Auto 行 + ScrollViewer.MaxHeight 上限，
            // 没有任何弹性行，DesiredSize 即真实内容高度
            double contentWidth = WindowWidthDip - Root.Margin.Left - Root.Margin.Right;
            var infinite = new Windows.Foundation.Size(contentWidth, double.PositiveInfinity);
            TitleText.Measure(infinite);
            FooterPanel.Measure(infinite);
            double fixedH = 32 + TitleText.DesiredSize.Height + FooterPanel.DesiredSize.Height
                + Root.RowSpacing * 3 + Root.Margin.Bottom + 8;
            CardsScroll.MaxHeight = Math.Max(200, maxDip - fixedH);

            // 提示词框定高：取屏幕预算，上限用 XAML 里的 Height（大屏取值），下限 60。
            // 只减不增：输入不影响布局；发送进度行展开时只缩框让位，不让卡片区触顶出滚动条。
            // 留 8dip 余量，避免卡片区恰好触到 MaxHeight。
            // 卡片区直接量 CardsGrid 而不是 CardsScroll：后者此时已被上面的 MaxHeight 截断，量不出真实内容高度
            CardsGrid.Measure(infinite);
            double othersH = CardsGrid.DesiredSize.Height - PromptBox.DesiredSize.Height;
            PromptBox.Height = Math.Min(PromptBox.Height, Math.Max(60, Math.Floor(maxDip - fixedH - othersH - 8)));

            CardsScroll.Measure(infinite);
            double heightDip = fixedH + CardsScroll.DesiredSize.Height;
            if (heightDip > maxDip) heightDip = maxDip;
            AppWindow.ResizeClient(new SizeInt32(
                (int)Math.Ceiling(WindowWidthDip * scale),
                (int)Math.Ceiling(heightDip * scale)));

            // 初始位置由系统级联决定，长高后底边可能伸到任务栏下面：超出时上移，底边贴住工作区下沿
            var pos = AppWindow.Position;
            int maxTop = area.WorkArea.Y + area.WorkArea.Height - AppWindow.Size.Height;
            if (pos.Y > maxTop)
                AppWindow.Move(new PointInt32(pos.X, Math.Max(area.WorkArea.Y, maxTop)));

            App.BringToFront(this);
        }

        /// <summary>只在首次弹出时保持置顶；用户切到其他窗口后恢复正常层级。</summary>
        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
                App.ClearTopmost(this);
        }

        private int _sessionLoadGeneration;

        /// <summary>刷新会话下拉框：新会话 + 当前工作目录下的历史会话（按最近活跃排序）。
        /// kimi 直读本地 state.json（纯文件 IO，毫秒级）；opencode 走 v2 service API
        /// （打包进程里拉 CLI 走容器环境会非常慢，而 API 是毫秒级 localhost 调用）。</summary>
        private async void PopulateSessions()
        {
            int generation = ++_sessionLoadGeneration;
            _sessionSearchDebounce?.Stop();
            _lastSessionSearchText = null;

            string dir = WorkDirBox.Text.Trim();
            bool dirOk = Directory.Exists(dir);
            _selectedSession = null;
            RefreshSessionPickerLabel();
            FillSessionList(new List<SessionItem>(), dirOk ? "正在加载会话…" : null);

            if (!dirOk)
            {
                _recentSessions = new List<SessionItem>();
                return;
            }

            bool useKimi = AgentOpenCodeItem.IsChecked != true;
            var sessions = useKimi
                ? await Task.Run(() => QueryKimiSessions(dir))
                : await LoadOpenCodeSessionsAsync(dir);
            if (generation != _sessionLoadGeneration) return; // 期间又改了目录，丢弃过期结果

            _recentSessions = sessions ?? new List<SessionItem>();
            if (string.IsNullOrWhiteSpace(SessionSearchBox.Text))
                FillSessionList(_recentSessions, null);
        }

        /// <summary>重建会话选择器列表：「＋ 新会话」+ 给定会话；placeholder 非空时只显示占位项</summary>
        private void FillSessionList(List<SessionItem> sessions, string? placeholder)
        {
            SessionList.Items.Clear();
            if (placeholder != null)
            {
                SessionList.Items.Add(new SessionItem { Id = null, Label = placeholder, IsPlaceholder = true });
                return;
            }
            SessionList.Items.Add(new SessionItem { Id = null, Label = "＋ 新会话" });
            foreach (var s in sessions) SessionList.Items.Add(s);
        }

        private void RefreshSessionPickerLabel() =>
            SessionPickerText.Text = _selectedSession?.ToString() ?? "＋ 新会话";

        private void SessionFlyout_Opened(object sender, object e)
        {
            SessionSearchBox.Text = "";
            FillSessionList(_recentSessions, null);
            SessionSearchBox.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
        }

        private void SessionList_ItemClick(
            object sender, Microsoft.UI.Xaml.Controls.ItemClickEventArgs e)
        {
            if (e.ClickedItem is not SessionItem item || item.IsPlaceholder) return;
            _selectedSession = item.Id == null ? null : item;
            RefreshSessionPickerLabel();
            SessionPicker.Flyout.Hide();
            UpdateSendSummary();
        }

        /// <summary>会话搜索输入：本地过滤即时做（ListView 重建无回写，不存在事件风暴），
        /// 全量搜索走 300ms 防抖</summary>
        private void SessionSearchBox_TextChanged(
            object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
        {
            string trimmed = SessionSearchBox.Text.Trim();
            FillSessionList(trimmed.Length == 0
                ? _recentSessions
                : _recentSessions.Where(s => MatchesSession(s, trimmed)).ToList(), null);

            _sessionSearchDebounce ??= new DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(300) };
            _sessionSearchDebounce.Tick -= OnSessionSearchTick;
            _sessionSearchDebounce.Tick += OnSessionSearchTick;
            _sessionSearchDebounce.Stop();
            if (trimmed.Length > 0) _sessionSearchDebounce.Start();
        }

        private void SessionSearchBox_KeyDown(
            object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key != Windows.System.VirtualKey.Enter || SessionList.Items.Count == 0) return;
            if (SessionList.Items[0] is SessionItem item && !item.IsPlaceholder)
            {
                _selectedSession = item.Id == null ? null : item;
                RefreshSessionPickerLabel();
                SessionPicker.Flyout.Hide();
                UpdateSendSummary();
                e.Handled = true;
            }
        }

        private void OnSessionSearchTick(object? sender, object e)
        {
            _sessionSearchDebounce?.Stop();
            string trimmed = SessionSearchBox.Text.Trim();
            if (trimmed.Length > 0 && trimmed != _lastSessionSearchText)
            {
                _lastSessionSearchText = trimmed;
                SearchSessionsAsync(trimmed);
            }
        }

        private static bool MatchesSession(SessionItem s, string text) =>
            s.Title.Contains(text, StringComparison.OrdinalIgnoreCase) ||
            s.Label.Contains(text, StringComparison.OrdinalIgnoreCase);

        /// <summary>会话全量搜索：扩大范围（kimi 扫全部 state.json；opencode limit 提到 500）
        /// 再按标题过滤。结果到达时若搜索词或 agent 已变则丢弃。</summary>
        private async void SearchSessionsAsync(string text)
        {
            string dir = WorkDirBox.Text.Trim();
            if (!Directory.Exists(dir)) return;
            bool useKimi = AgentOpenCodeItem.IsChecked != true;
            var all = useKimi
                ? await Task.Run(() => QueryKimiSessions(dir, int.MaxValue))
                : await LoadOpenCodeSessionsAsync(dir, 500, int.MaxValue);
            if (SessionSearchBox.Text.Trim() != text) return;       // 搜索词已变，丢弃
            if ((AgentOpenCodeItem.IsChecked != true) != useKimi) return; // 期间切换了 agent，丢弃

            var matches = (all ?? new List<SessionItem>())
                .Where(s => MatchesSession(s, text)).ToList();
            FillSessionList(matches, null);
        }

        /// <summary>opencode：发现（必要时自动拉起）service 后经 API 列会话，
        /// 按工作目录过滤（客户端规范化斜杠与大小写）。
        /// service 起不来时返回 null——下拉框只剩「新会话」，发送时还会再试一次。
        /// limit/take 默认取最近少量；搜索时调用方放宽。</summary>
        private async Task<List<SessionItem>?> LoadOpenCodeSessionsAsync(
            string cwd, int limit = 50, int take = 20)
        {
            var api = await OpenCodeApi.EnsureRunningAsync();
            if (api == null) return null;
            var all = await api.ListSessionsAsync(limit);
            if (all == null) return null;

            static string Normalize(string p) => p.Replace('/', '\\').TrimEnd('\\');
            string target = Normalize(cwd);

            return all
                .Where(s => Normalize(s.Directory).Equals(target, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.Updated)
                .Take(take)
                .Select(s => new SessionItem
                {
                    Id = s.Id,
                    Busy = s.Busy,
                    UpdatedAt = s.Updated,
                    Title = string.IsNullOrWhiteSpace(s.Title) ? "未命名" : s.Title,
                    Label = (string.IsNullOrWhiteSpace(s.Title) ? "未命名" :
                            s.Title.Length > 24 ? s.Title[..24] + "…" : s.Title) +
                           (s.Updated > 0
                               ? $" · {DateTimeOffset.FromUnixTimeMilliseconds(s.Updated).LocalDateTime:MM-dd HH:mm}"
                               : ""),
                })
                .ToList();
        }

        /// <summary>扫描 kimi 的 sessions 目录，找指定 cwd 的会话（state.json 里有全部元数据）。
        /// take 默认 20；搜索时调用方传 int.MaxValue 全量匹配。</summary>
        private static List<SessionItem> QueryKimiSessions(string cwd, int take = 20)
        {
            var result = new List<SessionItem>();
            try
            {
                string? home = FindKimiHome();
                if (home == null) return result;
                string root = Path.Combine(home, "sessions");
                if (!Directory.Exists(root)) return result;

                static string Normalize(string p) => p.Replace('/', '\\').TrimEnd('\\');
                string target = Normalize(cwd);

                foreach (var wdDir in Directory.EnumerateDirectories(root, "wd_*"))
                {
                    foreach (var sessionDir in Directory.EnumerateDirectories(wdDir, "session_*"))
                    {
                        try
                        {
                            string statePath = Path.Combine(sessionDir, "state.json");
                            if (!File.Exists(statePath)) continue;
                            using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
                            var el = doc.RootElement;

                            if (el.TryGetProperty("archived", out var a) && a.GetBoolean()) continue;
                            string? sessionCwd = el.TryGetProperty("cwd", out var c) ? c.GetString() : null;
                            if (sessionCwd == null ||
                                !Normalize(sessionCwd).Equals(target, StringComparison.OrdinalIgnoreCase))
                                continue;

                            string id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                            if (string.IsNullOrEmpty(id)) continue;
                            string? title = el.TryGetProperty("title", out var t) ? t.GetString() : null;
                            if (string.IsNullOrWhiteSpace(title))
                                title = el.TryGetProperty("lastPrompt", out var lp) ? lp.GetString() : null;
                            title = string.IsNullOrWhiteSpace(title) ? "未命名" : title;
                            long updated = el.TryGetProperty("updatedAt", out var u) ? u.GetInt64() : 0;
                            result.Add(new SessionItem
                            {
                                Id = id,
                                Title = title,
                                Label = title.Length > 24 ? title[..24] + "…" : title,
                                UpdatedAt = updated,
                            });
                        }
                        catch { /* 单个 state.json 坏了不影响整体 */ }
                    }
                }
            }
            catch { /* 列不出会话就只留「新会话」 */ }

            return result
                .OrderByDescending(s => s.UpdatedAt)
                .Take(take)
                .Select(s => new SessionItem
                {
                    Id = s.Id,
                    Title = s.Title,
                    UpdatedAt = s.UpdatedAt,
                    Label = s.UpdatedAt > 0
                        ? $"{s.Label} · {DateTimeOffset.FromUnixTimeMilliseconds(s.UpdatedAt).LocalDateTime:MM-dd HH:mm}"
                        : s.Label
                })
                .ToList();
        }

        /// <summary>定位 kimi 的主目录（KIMI_CODE_HOME，或从 PATH 里的 kimi.exe 反推）</summary>
        private static string? FindKimiHome()
        {
            var home = Environment.GetEnvironmentVariable("KIMI_CODE_HOME");
            if (!string.IsNullOrEmpty(home) && Directory.Exists(home)) return home;
            string? kimi = FindOnPath("kimi.exe");
            if (kimi != null)
            {
                string? parent = Path.GetDirectoryName(Path.GetDirectoryName(kimi));
                if (!string.IsNullOrEmpty(parent) &&
                    Directory.Exists(Path.Combine(parent, "sessions")))
                    return parent;
            }
            return null;
        }

        /// <summary>模型下拉框加载代际：切换 agent 时递增，过期异步结果直接丢弃</summary>
        private int _modelLoadGeneration;

        /// <summary>opencode 模型列表加载中（点开下拉自动重试时防重入）</summary>
        private bool _opencodeModelsLoading;

        /// <summary>opencode 模型是否成功拉到过（false 时点开选择器自动重试）</summary>
        private bool _opencodeModelsLoaded;

        /// <summary>最近会话快照（搜索框为空时列表显示的内容）</summary>
        private List<SessionItem> _recentSessions = new();

        /// <summary>模型全量列表快照（输入过滤的数据源，不含「跟随默认模型」项）</summary>
        private List<ModelItem> _allModels = new();

        /// <summary>当前选中的会话（null = 新会话）/ 模型（null = 跟随默认模型）</summary>
        private SessionItem? _selectedSession;
        private ModelItem? _selectedModel;

        /// <summary>会话搜索防抖（300ms）：本地过滤即时做，全量搜索走防抖</summary>
        private DispatcherTimer? _sessionSearchDebounce;

        /// <summary>已搜索过的会话关键词（相同关键词不重复全量搜索）</summary>
        private string? _lastSessionSearchText;

        /// <summary>按当前选中的 Agent 刷新模型下拉框</summary>
        private void PopulateModels()
        {
            if (AgentOpenCodeItem.IsChecked == true)
                PopulateOpenCodeModels(_config?.LastModelOpenCode);
            else
                PopulateKimiModels(_config?.LastModel);
        }
        /// <summary>从 kimi config.toml 解析模型别名列表（纯文本解析，不引 TOML 库）</summary>
        private void PopulateKimiModels(string? lastModel)
        {
            _modelLoadGeneration++; // 丢弃在途的 opencode 加载结果

            string? defaultModel = null;
            var aliases = new List<string>();
            string? home = FindKimiHome();
            string? configPath = home == null ? null : Path.Combine(home, "config.toml");
            if (configPath != null && File.Exists(configPath))
            {
                try
                {
                    string? section = null;
                    foreach (var raw in File.ReadLines(configPath))
                    {
                        string line = raw.Trim();
                        if (line.StartsWith('['))
                        {
                            section = line;
                            // [models.xxx] 或 [models."xxx"]，提取别名
                            var m = Regex.Match(line, @"^\[models\.""?([^""\]]+)""?\]$");
                            if (m.Success) aliases.Add(m.Groups[1].Value);
                        }
                        else if (section == null)
                        {
                            var dm = Regex.Match(line, @"^default_model\s*=\s*""([^""]+)""");
                            if (dm.Success) defaultModel = dm.Groups[1].Value;
                        }
                    }
                }
                catch { /* 配置读不了就只留默认项 */ }
            }

            _allModels = aliases.Select(a => new ModelItem
            {
                Alias = a,
                Label = a == defaultModel ? $"{a}（默认）" : a
            }).ToList();
            ApplyModelSelection(lastModel);
            FillModelList(_allModels, true);
        }

        /// <summary>opencode 模型列表：先用磁盘缓存瞬时填充（cache-first），
        /// 后台再经 v2 service API 拉最新列表，比对有变化才更新下拉框并回写缓存。
        /// service 没起来 / 拉取失败 / 返回空时不动缓存，缓存内容照常可用。
        /// 冷启动（本进程拉起或缓存来自旧实例）时走收敛轮询：opencode 的配置策略
        /// （enabled/disabled_providers、默认模型）异步生效，就绪后立刻拉 /api/model
        /// 会拿到策略未应用的注册表原始视图，必须等默认模型对齐配置且列表稳定才采信。</summary>
        private async void PopulateOpenCodeModels(string? lastModel)
        {
            int generation = ++_modelLoadGeneration;
            _opencodeModelsLoading = true;
            try
            {
                var cache = LoadModelCache();
                bool hasCache = cache?.Models is { Count: > 0 };
                if (hasCache)
                {
                    _allModels = ToModelItems(ToBriefs(cache!.Models!), cache.DefaultAlias);
                    ApplyModelSelection(lastModel);
                    FillModelList(_allModels, true);
                }
                else
                {
                    _allModels = new List<ModelItem>();
                    _selectedModel = null;
                    RefreshModelPickerLabel();
                    FillModelList(_allModels, true, "正在连接 opencode 服务…");
                }

                var api = await OpenCodeApi.EnsureRunningAsync();
                if (generation != _modelLoadGeneration) return; // 期间切换了 agent，丢弃过期结果

                string? defaultAlias = null;
                List<OpenCodeApi.ModelBrief>? models = null;
                if (api != null)
                {
                    bool coldStart = OpenCodeApi.SpawnedNewService ||
                        cache?.ServiceId != api.ServiceId;
                    if (!coldStart)
                    {
                        defaultAlias = await api.DefaultModelAliasAsync();
                        models = await api.ListModelsAsync();
                    }
                    else
                    {
                        // 收敛轮询：默认模型与配置一致且连续两次结果相同才算稳定，
                        // 上限 12 次 × 4s（超时接受最新结果，好过拿不到）
                        string? expectedDefault = ReadConfiguredDefaultModel();
                        string? lastSig = null;
                        for (int t = 0; t < 12; t++)
                        {
                            if (t > 0)
                            {
                                await Task.Delay(4000);
                                if (generation != _modelLoadGeneration) return;
                            }
                            defaultAlias = await api.DefaultModelAliasAsync();
                            models = await api.ListModelsAsync();
                            if (generation != _modelLoadGeneration) return;
                            if (models == null || models.Count == 0) continue;
                            bool defaultReady =
                                expectedDefault == null || defaultAlias == expectedDefault;
                            string sig = defaultAlias + "\n" + string.Join("\n",
                                models.Select(m => m.Alias + "\t" + m.Name).OrderBy(s => s));
                            if (defaultReady && sig == lastSig) break; // 已收敛
                            lastSig = sig;
                        }
                    }
                }
                if (generation != _modelLoadGeneration) return;

                if (models == null || models.Count == 0)
                {
                    // 拉取失败不动缓存；连缓存都没有就清空列表，等点开选择器重试
                    _opencodeModelsLoaded = false;
                    if (!hasCache)
                    {
                        _allModels = new List<ModelItem>();
                        FillModelList(_allModels, true);
                    }
                    return;
                }

                // 与缓存比对（集合语义，顺序无关），有变化才刷新 UI 并回写缓存
                bool changed = !hasCache
                    || cache!.DefaultAlias != defaultAlias
                    || !SameModels(cache.Models!, models);
                _opencodeModelsLoaded = true;
                if (!changed) return; // 缓存已是最新，UI 填的就是它，什么都不动

                _allModels = ToModelItems(models, defaultAlias);
                ApplyModelSelection(lastModel);
                // 用户正在浮出层里搜索时不打扰其过滤视图
                if (string.IsNullOrWhiteSpace(ModelSearchBox.Text))
                    FillModelList(_allModels, true);
                SaveModelCache(new ModelCache
                {
                    DefaultAlias = defaultAlias,
                    ServiceId = api!.ServiceId,
                    Models = models.Select(m => new CachedModel
                    {
                        ProviderId = m.ProviderId,
                        ModelId = m.ModelId,
                        Name = m.Name,
                    }).ToList(),
                });
            }
            finally
            {
                if (generation == _modelLoadGeneration)
                {
                    _opencodeModelsLoading = false;
                    UpdateSendSummary();
                }
            }
        }

        /// <summary>从 ~/.config/opencode/opencode.jsonc 读顶层 "model" 配置（正则解析，容忍注释）。
        /// 读不到返回 null，此时冷启动收敛判定退化为仅要求列表稳定。</summary>
        private static string? ReadConfiguredDefaultModel()
        {
            try
            {
                string path = Path.Combine(
                    UserProfile, ".config", "opencode", "opencode.jsonc");
                if (!File.Exists(path)) return null;
                foreach (var raw in File.ReadLines(path))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("//")) continue;
                    var m = Regex.Match(line, @"^""model""\s*:\s*""([^""]+)""");
                    if (m.Success) return m.Groups[1].Value;
                }
            }
            catch { /* 配置读不了就只靠列表稳定判定 */ }
            return null;
        }

        private static List<ModelItem> ToModelItems(
            List<OpenCodeApi.ModelBrief> models, string? defaultAlias) =>
            models.Select(m =>
            {
                string label = m.Name.Length > 0 && m.Name != m.ModelId
                    ? $"{m.Alias} — {m.Name}"
                    : m.Alias;
                if (m.Alias == defaultAlias) label += "（默认）";
                return new ModelItem { Alias = m.Alias, Label = label };
            }).ToList();

        /// <summary>按优先级落实模型选中：当前已选 > 上次选择 > 列表里标（默认）的项 > 跟随默认。
        /// _allModels 必须先填充好。</summary>
        private void ApplyModelSelection(string? preferredAlias)
        {
            ModelItem? Find(string? alias) =>
                alias == null ? null : _allModels.FirstOrDefault(m => m.Alias == alias);
            string? defaultAlias = _allModels
                .FirstOrDefault(m => m.Label.EndsWith("（默认）"))?.Alias;
            _selectedModel = Find(_selectedModel?.Alias) ?? Find(preferredAlias) ?? Find(defaultAlias);
            RefreshModelPickerLabel();
        }

        private void RefreshModelPickerLabel() =>
            ModelPickerText.Text = _selectedModel?.Label ?? "（跟随默认模型）";

        /// <summary>重建模型选择器列表：「（跟随默认模型）」+ 给定模型（搜索时不含默认项）；
        /// placeholder 非空时只显示占位项</summary>
        private void FillModelList(List<ModelItem> models, bool includeDefault, string? placeholder = null)
        {
            ModelList.Items.Clear();
            if (placeholder != null)
            {
                ModelList.Items.Add(new ModelItem { Alias = null, Label = placeholder, IsPlaceholder = true });
                return;
            }
            if (includeDefault)
                ModelList.Items.Add(new ModelItem { Alias = null, Label = "（跟随默认模型）" });
            foreach (var m in models) ModelList.Items.Add(m);
            if (ModelList.Items.Count == 0)
                ModelList.Items.Add(new ModelItem { Alias = null, Label = "（无匹配模型）", IsPlaceholder = true });
        }

        private void ModelFlyout_Opened(object sender, object e)
        {
            ModelSearchBox.Text = "";
            FillModelList(_allModels, true);
            ModelSearchBox.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            // 上次拉取失败（从未成功拿到模型列表）时，点开选择器自动重试一次
            if (AgentOpenCodeItem.IsChecked == true &&
                !_opencodeModelsLoading && !_opencodeModelsLoaded)
                PopulateOpenCodeModels(_config?.LastModelOpenCode);
        }

        private void ModelList_ItemClick(
            object sender, Microsoft.UI.Xaml.Controls.ItemClickEventArgs e)
        {
            if (e.ClickedItem is not ModelItem item || item.IsPlaceholder) return;
            _selectedModel = item.Alias == null ? null : item;
            RefreshModelPickerLabel();
            ModelPicker.Flyout.Hide();
            UpdateSendSummary();
        }

        /// <summary>模型搜索输入：本地过滤全量快照，即时响应</summary>
        private void ModelSearchBox_TextChanged(
            object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
        {
            string trimmed = ModelSearchBox.Text.Trim();
            if (trimmed.Length == 0)
            {
                FillModelList(_allModels, true);
                return;
            }
            FillModelList(_allModels
                .Where(m => m.Label.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                .ToList(), false);
        }

        private void ModelSearchBox_KeyDown(
            object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key != Windows.System.VirtualKey.Enter || ModelList.Items.Count == 0) return;
            if (ModelList.Items[0] is ModelItem item && !item.IsPlaceholder)
            {
                _selectedModel = item.Alias == null ? null : item;
                RefreshModelPickerLabel();
                ModelPicker.Flyout.Hide();
                UpdateSendSummary();
                e.Handled = true;
            }
        }

        private static List<OpenCodeApi.ModelBrief> ToBriefs(List<CachedModel> cached) =>
            cached.Select(c => new OpenCodeApi.ModelBrief
            {
                ProviderId = c.ProviderId,
                ModelId = c.ModelId,
                Name = c.Name,
            }).ToList();

        /// <summary>集合语义比对（顺序无关），别名和显示名都一致才算没变</summary>
        private static bool SameModels(List<CachedModel> a, List<OpenCodeApi.ModelBrief> b)
        {
            string Key(string alias, string name) => alias + "\t" + name;
            return a.Select(m => Key(m.ProviderId + "/" + m.ModelId, m.Name)).OrderBy(s => s)
                .SequenceEqual(b.Select(m => Key(m.Alias, m.Name)).OrderBy(s => s));
        }

        private void SelectAllButton_Click(object sender, RoutedEventArgs e)
        {
            foreach (var check in _fileChecks) check.IsChecked = true;
            UpdateSelectionSummary();
        }

        private void SelectNoneButton_Click(object sender, RoutedEventArgs e)
        {
            foreach (var check in _fileChecks) check.IsChecked = false;
            UpdateSelectionSummary();
        }

        private void UpdateSelectionSummary()
        {
            var selected = SelectedFiles;
            long totalBytes = selected.Sum(GetFileSize);
            SelectionSummaryText.Text = $"已选 {selected.Count} 个文件 · {FormatFileSize(totalBytes)}";
            RenderPreview();
            UpdateSendSummary();
        }

        /// <summary>实时预览：渲染 {dir}/{files} 替换后的最终文本，替换部分主题色高亮。
        /// 替换规则与 Send_Click 里实际发送的拼接完全一致（所见即所发）。</summary>
        private void RenderPreview()
        {
            if (_payload == null || PreviewText == null) return;
            var inlines = PreviewText.Inlines;
            inlines.Clear();
            var selected = SelectedFiles;
            string filesText = selected.Count > 0
                ? BuildFileList(_payload.Dir, selected)
                : "（未选择文件）";
            var accent = ResolveAccentBrush();
            string template = PromptBox.Text ?? "";
            int pos = 0;
            foreach (Match m in Regex.Matches(template, @"\{dir\}|\{files\}"))
            {
                if (m.Index > pos)
                    inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = template[pos..m.Index] });
                inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = m.Value == "{dir}" ? _payload.Dir : filesText,
                    Foreground = accent,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
                pos = m.Index + m.Length;
            }
            if (pos < template.Length)
                inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = template[pos..] });
        }

        /// <summary>从 XAML 参照元素优先取已解析的系统主题色画刷（与编号徽章、复选框保持一致）；
        /// 取不到再走 ThemeDictionaries 和 Fluent 标准色兜底。</summary>
        private Microsoft.UI.Xaml.Media.Brush ResolveAccentBrush()
        {
            if (AccentTextRef?.Foreground is Microsoft.UI.Xaml.Media.Brush refBrush)
                return refBrush;
            bool dark = Root.ActualTheme == Microsoft.UI.Xaml.ElementTheme.Dark;
            var dicts = Application.Current.Resources.ThemeDictionaries;
            if (dicts.TryGetValue(dark ? "Dark" : "Default", out var dictObj) &&
                dictObj is ResourceDictionary dict &&
                dict.TryGetValue("AccentTextFillColorPrimaryBrush", out var brushObj) &&
                brushObj is Microsoft.UI.Xaml.Media.Brush themeBrush)
                return themeBrush;
            return new Microsoft.UI.Xaml.Media.SolidColorBrush(dark
                ? Windows.UI.Color.FromArgb(255, 76, 194, 255)    // #4CC2FF
                : Windows.UI.Color.FromArgb(255, 0, 103, 192));   // #0067C0
        }

        /// <summary>发送汇总行：chip（agent/会话/模型）+ 附加信息文本，发送前一眼核对</summary>
        private void UpdateSendSummary()
        {
            if (_payload == null || SendSummaryPanel == null) return;
            var panel = SendSummaryPanel.Children;
            panel.Clear();

            string agentName = AgentOpenCodeItem.IsChecked == true ? "OpenCode" : "Kimi Code";
            var session = _selectedSession;
            string sessionLabel = session == null ? "新会话" : session.Label;
            int sep = sessionLabel.IndexOf(" · ", StringComparison.Ordinal);
            if (sep > 0) sessionLabel = sessionLabel[..sep]; // 去掉日期后缀
            string modelLabel = _selectedModel?.Label ?? "默认模型";

            AddSummaryText("发送到");
            AddSummaryChip(agentName);
            AddSummaryChip(sessionLabel);
            AddSummaryChip(modelLabel);
            AddSummaryText($"· 含 {SelectedFiles.Count} 个文件");
            if (OpenTuiCheck.IsEnabled && OpenTuiCheck.IsChecked == true) AddSummaryText("· 发后弹会话窗");
            if (AutoApproveCheck.IsEnabled && AutoApproveCheck.IsChecked == true) AddSummaryText("· 自动批准");
            if (session?.Busy == true)
            {
                AddSummaryText("·");
                var warnRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var warnIcon = MakeIcon("warn");
                warnIcon.Margin = new Thickness(0, 0, 4, 0);
                warnRow.Children.Add(warnIcon);
                warnRow.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock
                {
                    Text = "该会话正在运行中", FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = ResolveSystemBrush("SystemFillColorCautionBrush",
                        Windows.UI.Color.FromArgb(255, 252, 167, 38))
                });
                panel.Add(warnRow);
            }
        }

        private void AddSummaryText(string text)
        {
            SendSummaryPanel.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = text, FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ResolveTextSecondaryBrush()
            });
        }

        private void AddSummaryChip(string text)
        {
            // chip 不能无限长：模型名带 "别名 — 全名（默认）" 会把汇总行撑爆，超长截断
            if (text.Length > 24) text = text[..24] + "…";
            var chip = new Border
            {
                CornerRadius = new CornerRadius(99),
                Padding = new Thickness(8, 1, 8, 1),
                Background = ChipFillRef.Background, // ThemeResource 已在参照元素上解析好
                VerticalAlignment = VerticalAlignment.Center,
                Child = new Microsoft.UI.Xaml.Controls.TextBlock
                {
                    Text = text, FontSize = 11.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = ResolveAccentBrush()
                }
            };
            SendSummaryPanel.Children.Add(chip);
        }

        /// <summary>Assets/icons 下的 SVG 图标（线性双色风格，深浅主题均直接可用）</summary>
        private static Microsoft.UI.Xaml.Media.Imaging.SvgImageSource LoadIcon(string name) =>
            new(new Uri($"ms-appx:///Assets/icons/{name}.svg"));

        private static Microsoft.UI.Xaml.Controls.Image MakeIcon(string name, double size = 14) =>
            new()
            {
                Source = LoadIcon(name),
                Width = size,
                Height = size,
                VerticalAlignment = VerticalAlignment.Center
            };

        /// <summary>文件类型对应的图标资源名，提升清单扫读性</summary>
        private static string IconNameForFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext switch
            {
                ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" => "image",
                ".xlsx" or ".xls" or ".csv" => "excel",
                ".txt" or ".md" or ".log" => "doc",
                ".zip" or ".rar" or ".7z" => "zip",
                ".html" or ".htm" => "web",
                ".mp4" or ".mov" or ".avi" => "video",
                ".mp3" or ".wav" or ".m4a" => "audio",
                _ => "clip"
            };
        }

        /// <summary>全局（非主题字典）资源直接取；取不到用给定颜色兜底</summary>
        private static Microsoft.UI.Xaml.Media.Brush ResolveSystemBrush(string key, Windows.UI.Color fallback)
        {
            try
            {
                if (Application.Current.Resources.TryGetValue(key, out var b) &&
                    b is Microsoft.UI.Xaml.Media.Brush brush)
                    return brush;
            }
            catch { }
            return new Microsoft.UI.Xaml.Media.SolidColorBrush(fallback);
        }

        /// <summary>ThemeDictionaries 在 WinUI 3 上没有 Dark/Default 键（踩过坑），
        /// 主题色文本刷色只能按 ActualTheme 手工兜底（Fluent 令牌值）</summary>
        private Microsoft.UI.Xaml.Media.Brush ResolveTextSecondaryBrush()
        {
            bool dark = Root.ActualTheme == Microsoft.UI.Xaml.ElementTheme.Dark;
            return new Microsoft.UI.Xaml.Media.SolidColorBrush(dark
                ? Windows.UI.Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF)   // TextFillColorSecondary dark
                : Windows.UI.Color.FromArgb(0x9B, 0x00, 0x00, 0x00)); // TextFillColorSecondary light
        }

        private static long GetFileSize(string path)
        {
            try { return new FileInfo(path).Length; }
            catch { return 0; }
        }

        private static string FormatFileSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double size = bytes;
            int unit = 0;
            while (size >= 1024 && unit < units.Length - 1)
            {
                size /= 1024;
                unit++;
            }
            return unit == 0 ? $"{bytes} B" : $"{size:0.#} {units[unit]}";
        }

        private void OpenDir_Click(object sender, RoutedEventArgs e)
        {
            if (_payload != null && Directory.Exists(_payload.Dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_payload.Dir}\"") { UseShellExecute = true });
        }

        private async void Send_Click(object sender, RoutedEventArgs e)
        {
            if (_payload == null) return;
            string shareDir = _payload.Dir;
            string workDir = WorkDirBox.Text.Trim();

            if (!Directory.Exists(workDir))
            {
                ShowSendNotice($"工作目录不存在：{workDir}");
                return;
            }

            bool useKimi = AgentOpenCodeItem.IsChecked != true;
            string? sessionId = _selectedSession?.Id;
            string? modelAlias = _selectedModel?.Alias;

            var selected = SelectedFiles;
            if (selected.Count == 0)
            {
                ShowSendNotice("请至少勾选一个文件");
                return;
            }

            try
            {
                // 1. 提示词渲染 + 落盘（两个分支共享；落盘留存，事后可查 agent 收到了什么）
                string prompt = PromptBox.Text
                    .Replace("{dir}", shareDir)
                    .Replace("{files}", BuildFileList(shareDir, selected));
                File.WriteAllText(Path.Combine(shareDir, "prompt.txt"), prompt, new UTF8Encoding(true));

                if (useKimi)
                {
                    // kimi 走 CLI 老路径：启动脚本 + 拉终端（kimi 没有 service API）
                    string ps1 =
                        "$prompt = Get-Content -LiteralPath \"$PSScriptRoot\\prompt.txt\" -Raw -Encoding UTF8\r\n" +
                        $"Set-Location \"{workDir}\"\r\n" +
                        BuildKimiCommands(sessionId, modelAlias);
                    string ps1Path = Path.Combine(shareDir, "start-agent.ps1");
                    File.WriteAllText(ps1Path, ps1, new UTF8Encoding(true));

                    SaveRecent(workDir, "kimi", modelAlias, null, null);

                    // 打包进程的 PATH/LOCALAPPDATA 是虚拟化的，
                    // wt/pwsh 要用真实用户路径探测，找不到再退化
                    string shellArgs = $"-NoExit -ExecutionPolicy Bypass -File \"{ps1Path}\"";
                    string? wt = FindRealWindowsApps("wt.exe") ?? FindOnPath("wt.exe");
                    string shell = FindRealWindowsApps("pwsh.exe") ?? "powershell.exe";
                    ProcessStartInfo psi = wt != null
                        ? new ProcessStartInfo(wt, $"-d \"{workDir}\" \"{shell}\" {shellArgs}")
                        : new ProcessStartInfo(shell, shellArgs) { WorkingDirectory = workDir };
                    psi.UseShellExecute = true;
                    Process.Start(psi);
                    Close();
                    return;
                }

                // opencode 走 v2 service API：发现的地址就是 TUI 连的服务，
                // prompt 发过去直接进入该会话，用户开着的 TUI 能立即看到
                SendButton.IsEnabled = false;
                // 进度显示：转圈 + 分步状态。service 受理前窗口会静默停留数秒，没有动效看着像卡死
                BeginSendProgress("连接 opencode service…");
                var api = await OpenCodeApi.EnsureRunningAsync()
                    ?? throw new Exception(
                        "无法连接 opencode service（已尝试自动启动）。可先手动运行 opencode service start 再重试");

                bool autoApprove = AutoApproveCheck.IsChecked == true;
                if (sessionId == null)
                {
                    // 新会话：标题/工作目录/模型/权限一次带齐
                    UpdateSendProgress("创建会话…");
                    sessionId = await api.CreateSessionAsync(
                        $"微信转发 {DateTime.Now:MM-dd HH:mm}", workDir, modelAlias, autoApprove);
                    if (sessionId == null) throw new Exception("创建会话失败");
                }
                else if (modelAlias != null)
                {
                    // 已有会话：尝试切到所选模型，失败就用会话原模型继续（不阻塞发送）
                    UpdateSendProgress("切换模型…");
                    await api.SwitchModelAsync(sessionId, modelAlias);
                }

                UpdateSendProgress("正在投递任务…");
                if (!await api.PromptAsync(sessionId, prompt))
                    throw new Exception("发送失败（service 拒绝了 prompt）");

                SaveRecent(workDir, "opencode", modelAlias,
                    OpenTuiCheck.IsChecked == true, autoApprove);

                if (OpenTuiCheck.IsChecked == true)
                    LaunchTui(api, sessionId, workDir);

                EndSendProgress();
                SendProgressText.Text = OpenTuiCheck.IsChecked == true
                    ? "已发送 ✓ 会话窗口已打开"
                    : "已发送 ✓ 已发到 opencode service，agent 正在处理；随时可用 opencode 打开该会话接力";
                await Task.Delay(1500);
                Close();
            }
            catch (Exception ex)
            {
                EndSendProgress();
                SendProgressText.Text = "发送失败：" + ex.Message;
                SendButton.IsEnabled = true;
            }
        }

        // ---------- 发送进度显示（发送按钮下方的进度行）----------

        /// <summary>当前步骤文字；超过 2 秒未发送完成时在后面补一句慢因说明</summary>
        private string _sendStatus = "";
        private bool _sendSlowHint;
        private DispatcherTimer? _sendSlowTimer;

        /// <summary>进入发送中状态：展开进度行（转圈 + 分步状态），窗口同步增高不挤压卡片区</summary>
        private void BeginSendProgress(string status)
        {
            ShowSendNotice("");
            SendProgress.IsActive = true;
            _sendSlowHint = false;
            _sendSlowTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _sendSlowTimer.Tick -= OnSendSlowTick;
            _sendSlowTimer.Tick += OnSendSlowTick;
            _sendSlowTimer.Start();
            UpdateSendProgress(status);
        }

        /// <summary>在进度行（发送按钮下方）显示一条不带转圈的提示：表单校验未通过时用；
        /// 首次展开时让窗口同步增高，之后只换文字</summary>
        private void ShowSendNotice(string text)
        {
            if (SendProgressPanel.Visibility == Visibility.Collapsed)
            {
                SendProgressPanel.Visibility = Visibility.Visible;
                ResizeToFit();
            }
            SendProgressText.Text = text;
        }

        private void UpdateSendProgress(string status)
        {
            _sendStatus = status;
            SendProgressText.Text = _sendSlowHint
                ? status + "（opencode 正在初始化会话、加载插件与 MCP，请稍候）"
                : status;
        }

        /// <summary>超过 2 秒仍在发送：补一句慢因说明，让等待看起来有原因</summary>
        private void OnSendSlowTick(object? sender, object e)
        {
            _sendSlowTimer?.Stop();
            _sendSlowHint = true;
            UpdateSendProgress(_sendStatus);
        }

        /// <summary>结束发送中状态（成功或失败）：停转圈与计时；转圈保留占位，结果文字不跳位</summary>
        private void EndSendProgress()
        {
            _sendSlowTimer?.Stop();
            _sendSlowHint = false;
            SendProgress.IsActive = false;
        }

        /// <summary>记住这次的选择（目录进最近列表，最多 10 个）。
        /// openTui/autoApprove 传 null 表示本次不改变该项记忆（如 kimi 分支）。</summary>
        private void SaveRecent(
            string workDir, string agent, string? modelAlias, bool? openTui, bool? autoApprove)
        {
            var cfg = LoadConfig() ?? new BridgeConfig();
            cfg.LastWorkDir = workDir;
            cfg.LastAgent = agent;
            if (agent == "kimi") cfg.LastModel = modelAlias;
            else cfg.LastModelOpenCode = modelAlias;
            if (openTui.HasValue) cfg.LastOpenTui = openTui;
            if (autoApprove.HasValue) cfg.LastAutoApprove = autoApprove;
            var recent = cfg.RecentDirs ?? new List<string>();
            recent.RemoveAll(d => string.Equals(d, workDir, StringComparison.OrdinalIgnoreCase));
            recent.Insert(0, workDir);
            cfg.RecentDirs = recent.Take(10).ToList();
            SaveConfig(cfg);
        }

        /// <summary>发送成功后弹 Windows Terminal 直连 service 里的该会话
        /// （opencode --server <url> -s <id>），实时看 agent 执行、随时接力。
        /// 服务密码只通过子进程环境变量传递，不写入命令行或日志。</summary>
        private void LaunchTui(OpenCodeApi api, string sessionId, string workDir)
        {
            string? exe = OpenCodeApi.FindExe();
            string target = exe != null ? $"\"{exe}\"" : "opencode";
            string args = $"--server {api.BaseUrl} -s \"{sessionId}\"";
            string? wt = FindRealWindowsApps("wt.exe") ?? FindOnPath("wt.exe");
            ProcessStartInfo psi = wt != null
                ? new ProcessStartInfo(wt, $"-d \"{workDir}\" {target} {args}")
                : new ProcessStartInfo(target, args) { WorkingDirectory = workDir };
            psi.UseShellExecute = false;
            if (api.Password != null)
                psi.Environment["OPENCODE_PASSWORD"] = api.Password;
            Process.Start(psi);
        }

        /// <summary>仅复制：不启动 Agent，把渲染好的提示词（含路径和文件清单）放剪贴板，
        /// 用户粘贴到已经在运行的会话里。窗口很快关闭，所以要 Flush 让剪贴板内容存活。</summary>
        private async void CopyOnly_Click(object sender, RoutedEventArgs e)
        {
            if (_payload == null) return;
            try
            {
                var selected = SelectedFiles;
                if (selected.Count == 0)
                {
                    TitleText.Text = "请至少勾选一个文件";
                    return;
                }
                string prompt = PromptBox.Text
                    .Replace("{dir}", _payload.Dir)
                    .Replace("{files}", BuildFileList(_payload.Dir, selected));

                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(prompt);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();

                TitleText.Text = "已复制到剪贴板，去 Agent 里粘贴吧";
                await Task.Delay(1200);
                Close();
            }
            catch (Exception ex)
            {
                TitleText.Text = "复制失败：" + ex.Message;
            }
        }

        /// <summary>{files} 占位符的渲染：逐行相对路径，解压目录层级直接可见，
        /// agent 拼上 {dir} 就是真实路径，不用全盘搜。</summary>
        private static string BuildFileList(string dir, IEnumerable<string> files) =>
            string.Join("\n", files.Select(f => "- " + Path.GetRelativePath(dir, f)));

        /// <summary>kimi 的 CLI 命令（先 headless 出第一轮回答，再接回同一会话进交互模式）。
        /// 指定了会话则用 -S 精确恢复；否则 -c/--continue 接最近一次。</summary>
        private static string BuildKimiCommands(string? sessionId, string? modelAlias)
        {
            string m = modelAlias != null ? $" -m \"{modelAlias}\"" : "";
            if (sessionId != null)
                return $"kimi -p $prompt{m} -S \"{sessionId}\" --add-dir \"$PSScriptRoot\"\r\n" +
                       $"kimi -S \"{sessionId}\"{m}\r\n";
            return $"kimi -p $prompt{m} --add-dir \"$PSScriptRoot\"\r\nkimi -c{m}\r\n";
        }

        /// <summary>打包进程的 LOCALAPPDATA 被虚拟化，用真实用户路径找 WindowsApps 下的应用别名</summary>
        private static string? FindRealWindowsApps(string exeName)
        {
            string p = Path.Combine(UserProfile, "AppData", "Local", "Microsoft", "WindowsApps", exeName);
            return File.Exists(p) ? p : null;
        }

        private static string? FindOnPath(string exeName)
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv)) return null;
            foreach (var dir in pathEnv.Split(Path.PathSeparator))
            {
                try
                {
                    string full = Path.Combine(dir, exeName);
                    if (File.Exists(full)) return full;
                }
                catch { /* 忽略非法目录 */ }
            }
            return null;
        }

        private static ModelCache? LoadModelCache()
        {
            try
            {
                if (File.Exists(ModelCachePath))
                    return JsonSerializer.Deserialize<ModelCache>(File.ReadAllText(ModelCachePath));
            }
            catch { /* 缓存坏了就重新拉 */ }
            return null;
        }

        private static void SaveModelCache(ModelCache cache)
        {
            try
            {
                File.WriteAllText(ModelCachePath, JsonSerializer.Serialize(cache), new UTF8Encoding(true));
            }
            catch { /* 写不进缓存不影响主流程 */ }
        }

        private static BridgeConfig? LoadConfig()
        {
            try
            {
                if (File.Exists(ConfigPath))
                    return JsonSerializer.Deserialize<BridgeConfig>(File.ReadAllText(ConfigPath));
            }
            catch { /* 配置坏了就用默认 */ }
            return null;
        }

        private static void SaveConfig(BridgeConfig config)
        {
            try
            {
                File.WriteAllText(ConfigPath, JsonSerializer.Serialize(config), new UTF8Encoding(true));
            }
            catch { /* 记不住也不影响主流程 */ }
        }
    }
}
