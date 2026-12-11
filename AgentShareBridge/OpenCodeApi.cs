using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace AgentShareBridge
{
    /// <summary>opencode v2 后台 service 的发现与 HTTP API 客户端。
    /// v2 的默认形态就是常驻后台服务：地址和密码注册在
    /// ~/.local/state/opencode/service.json，TUI / CLI 都默认连它——
    /// 通过 API 发的 prompt 直接进入 service 里的会话，
    /// 用户开着的 TUI 能立即看到会话在跑。</summary>
    internal sealed class OpenCodeApi
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
        // 冷启动后首次 prompt 还要初始化工作目录的插件和 MCP，不能沿用查询请求的 10 秒超时。
        private static readonly HttpClient PromptHttp = new() { Timeout = TimeSpan.FromMinutes(2) };

        private static string UserProfile =>
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // v2 service 注册文件：{ id, version, url, pid, password }
        private static string ServiceJsonPath => Path.Combine(
            UserProfile, ".local", "state", "opencode", "service.json");

        public string BaseUrl { get; }
        internal string? Password { get; }

        /// <summary>service.json 里的实例 id：每次 service start 都会换，
        /// 用于判断模型缓存是否来自上一次（可能已死的）服务实例</summary>
        public string? ServiceId { get; }

        /// <summary>最近一次 EnsureRunningAsync 是否由本进程拉起了新 service。
        /// 冷启动后配置策略（enabled/disabled_providers、默认模型）异步生效，
        /// 此时段 /api/model 返回的是策略未应用的注册表原始视图，不能写缓存</summary>
        public static bool SpawnedNewService { get; private set; }

        private OpenCodeApi(string baseUrl, string? password, string? serviceId)
        {
            BaseUrl = baseUrl.TrimEnd('/');
            Password = string.IsNullOrEmpty(password) ? null : password;
            ServiceId = serviceId;
        }

        // ---------- 发现与自动拉起 ----------

        /// <summary>读 service.json 并做健康检查；不存在或服务无响应返回 null</summary>
        public static async Task<OpenCodeApi?> TryDiscoverAsync()
        {
            try
            {
                if (!File.Exists(ServiceJsonPath)) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(ServiceJsonPath));
                var root = doc.RootElement;
                string? url = root.TryGetProperty("url", out var u) ? u.GetString() : null;
                string? password = root.TryGetProperty("password", out var p) ? p.GetString() : null;
                string? id = root.TryGetProperty("id", out var i) ? i.GetString() : null;
                if (string.IsNullOrEmpty(url)) return null;
                var api = new OpenCodeApi(url, password, id);
                return await api.HealthCheckAsync() ? api : null;
            }
            catch { /* 注册文件坏了当不存在 */ return null; }
        }

        /// <summary>确保 service 在运行：先发现已运行的，失败则拉起 opencode service start
        /// 并轮询注册文件等就绪。service start 幂等：已在跑就复用，没在跑才 spawn。</summary>
        public static async Task<OpenCodeApi?> EnsureRunningAsync()
        {
            SpawnedNewService = false;
            var existing = await TryDiscoverAsync();
            if (existing != null) return existing;

            string? exe = FindExe();
            if (exe == null) return null;
            try
            {
                Process.Start(new ProcessStartInfo(exe, "service start")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
            }
            catch { return null; }

            // 轮询等注册文件出现且健康。service 冷启动一般几秒，但打包进程里
            // 拉起子进程慢、且可能先跑自动升级（实测数分钟），放宽到 60s 上限
            for (int i = 0; i < 120; i++)
            {
                await Task.Delay(500);
                var api = await TryDiscoverAsync();
                if (api != null)
                {
                    SpawnedNewService = true;
                    return api;
                }
            }
            return null;
        }

        /// <summary>定位 opencode.exe。打包进程的 PATH 被虚拟化，
        /// PATH 找不到再试真实用户目录（~/.opencode/bin 是官方入口）。</summary>
        public static string? FindExe()
        {
            string? onPath = FindOnPath("opencode.exe");
            if (onPath != null) return onPath;
            string p = Path.Combine(UserProfile, ".opencode", "bin", "opencode.exe");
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

        // ---------- 数据模型 ----------

        public sealed class SessionBrief
        {
            public string Id = "";
            public string Title = "";
            public string Directory = "";
            public long Updated;
            public bool Busy;
        }

        public sealed class ModelBrief
        {
            public string ProviderId = "";
            public string ModelId = "";
            public string Name = "";
            public string Alias => $"{ProviderId}/{ModelId}";
        }

        // ---------- 业务端点 ----------

        /// <summary>列最近的根会话（排除归档和子代理会话）。
        /// 目录过滤在客户端做：v2 存储里是正斜杠、Windows 输入是反斜杠，
        /// 客户端规范化匹配规避语义差异。</summary>
        public async Task<List<SessionBrief>?> ListSessionsAsync(int limit = 50)
        {
            using var doc = await GetJsonAsync(
                $"/api/session?limit={limit}&order=desc&archived=false&parentID=null");
            if (doc == null) return null;
            var result = new List<SessionBrief>();
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array) return result;

            foreach (var s in data.EnumerateArray())
            {
                string id = s.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(id)) continue;
                var brief = new SessionBrief { Id = id };
                if (s.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String)
                    brief.Title = t.GetString() ?? "";
                if (s.TryGetProperty("location", out var loc) &&
                    loc.ValueKind == JsonValueKind.Object &&
                    loc.TryGetProperty("directory", out var dirEl) &&
                    dirEl.ValueKind == JsonValueKind.String)
                    brief.Directory = dirEl.GetString() ?? "";
                if (s.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.Object)
                {
                    if (time.TryGetProperty("updated", out var up) &&
                        up.ValueKind == JsonValueKind.Number && up.TryGetInt64(out long upd))
                        brief.Updated = upd;
                    // busy > idle 才算运行中（跑完的会话两个字段都有值）
                    if (time.TryGetProperty("busy", out var busyEl) &&
                        busyEl.ValueKind == JsonValueKind.Number && busyEl.TryGetInt64(out long busy))
                    {
                        long idle = -1;
                        if (time.TryGetProperty("idle", out var idleEl) &&
                            idleEl.ValueKind == JsonValueKind.Number && idleEl.TryGetInt64(out long v))
                            idle = v;
                        brief.Busy = busy > 0 && (idle < 0 || busy > idle);
                    }
                }
                result.Add(brief);
            }
            return result;
        }

        /// <summary>列可用模型（enabled=false 的过滤掉）</summary>
        public async Task<List<ModelBrief>?> ListModelsAsync()
        {
            using var doc = await GetJsonAsync("/api/model");
            if (doc == null) return null;
            var result = new List<ModelBrief>();
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array) return result;

            foreach (var m in data.EnumerateArray())
            {
                if (m.TryGetProperty("enabled", out var en) &&
                    en.ValueKind == JsonValueKind.False) continue;
                string providerId = m.TryGetProperty("providerID", out var p) ? p.GetString() ?? "" : "";
                string modelId = m.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "";
                if (providerId.Length == 0 || modelId.Length == 0) continue;
                result.Add(new ModelBrief
                {
                    ProviderId = providerId,
                    ModelId = modelId,
                    Name = m.TryGetProperty("name", out var n) &&
                           n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "",
                });
            }
            return result;
        }

        /// <summary>默认模型别名（providerID/modelID），没有则 null</summary>
        public async Task<string?> DefaultModelAliasAsync()
        {
            using var doc = await GetJsonAsync("/api/model/default");
            if (doc == null) return null;
            if (!doc.RootElement.TryGetProperty("data", out var d) ||
                d.ValueKind != JsonValueKind.Object) return null;
            string? providerId = d.TryGetProperty("providerID", out var p) ? p.GetString() : null;
            string? modelId = d.TryGetProperty("id", out var id) ? id.GetString() : null;
            return providerId != null && modelId != null ? $"{providerId}/{modelId}" : null;
        }

        /// <summary>创建会话（带标题/工作目录/模型/自动批准权限），返回会话 ID。
        /// 自动批准通过 permissions 规则集实现（对应 CLI 的 --auto）；
        /// 若服务端不认通配规则导致 400，降级为不带权限重试（尽力而为）。</summary>
        public async Task<string?> CreateSessionAsync(
            string title, string workDir, string? modelAlias, bool autoApprove)
        {
            var body = new Dictionary<string, object?>
            {
                ["title"] = title,
                ["location"] = new Dictionary<string, object?> { ["directory"] = workDir },
            };
            if (TrySplitAlias(modelAlias, out var provider, out var model))
                body["model"] = new Dictionary<string, object?>
                {
                    ["providerID"] = provider,
                    ["id"] = model,
                };
            if (autoApprove)
                body["permissions"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["action"] = "*", ["resource"] = "*", ["effect"] = "allow",
                    }
                };

            string? id = await CreateSessionRawAsync(body);
            if (id == null && autoApprove)
            {
                body.Remove("permissions");
                id = await CreateSessionRawAsync(body);
            }
            return id;
        }

        private async Task<string?> CreateSessionRawAsync(Dictionary<string, object?> body)
        {
            using var doc = await PostJsonAsync("/api/session", JsonSerializer.Serialize(body));
            if (doc == null) return null;
            return doc.RootElement.TryGetProperty("data", out var d) &&
                   d.TryGetProperty("id", out var id)
                ? id.GetString()
                : null;
        }

        /// <summary>给已有会话切换模型</summary>
        public async Task<bool> SwitchModelAsync(string sessionId, string modelAlias)
        {
            if (!TrySplitAlias(modelAlias, out var provider, out var model)) return false;
            var body = new Dictionary<string, object?>
            {
                ["model"] = new Dictionary<string, object?>
                {
                    ["providerID"] = provider,
                    ["id"] = model,
                }
            };
            return await PostJsonAsync($"/api/session/{sessionId}/model",
                JsonSerializer.Serialize(body)) != null;
        }

        /// <summary>向会话发送 prompt，agent loop 在 service 里执行</summary>
        public async Task<bool> PromptAsync(string sessionId, string text)
        {
            var body = JsonSerializer.Serialize(new { text });
            return await PostJsonAsync($"/api/session/{sessionId}/prompt", body, PromptHttp) != null;
        }

        // ---------- HTTP 基础 ----------

        private async Task<bool> HealthCheckAsync()
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/api/info");
                ApplyAuth(req);
                using var resp = await Http.SendAsync(req);
                return resp.IsSuccessStatusCode;
            }
            catch { return false; }
        }

        private void ApplyAuth(HttpRequestMessage req)
        {
            if (Password == null) return;
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"opencode:{Password}")));
        }

        private async Task<JsonDocument?> GetJsonAsync(string path)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
                ApplyAuth(req);
                using var resp = await Http.SendAsync(req);
                if (!resp.IsSuccessStatusCode) return null;
                return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            }
            catch { return null; }
        }

        private async Task<JsonDocument?> PostJsonAsync(
            string path, string jsonBody, HttpClient? client = null)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path);
                ApplyAuth(req);
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var resp = await (client ?? Http).SendAsync(req);
                if (!resp.IsSuccessStatusCode) return null;
                string body = await resp.Content.ReadAsStringAsync();
                return body.Length == 0 ? null : JsonDocument.Parse(body);
            }
            catch { return null; }
        }

        /// <summary>拆 "provider/model" 别名（provider 名不含斜杠，从最后一个 / 拆）</summary>
        private static bool TrySplitAlias(
            string? alias, out string provider, out string model)
        {
            provider = model = "";
            if (string.IsNullOrWhiteSpace(alias)) return false;
            int idx = alias.LastIndexOf('/');
            if (idx <= 0 || idx == alias.Length - 1) return false;
            provider = alias[..idx];
            model = alias[(idx + 1)..];
            return true;
        }
    }
}
