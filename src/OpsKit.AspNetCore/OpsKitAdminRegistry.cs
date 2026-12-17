using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpsKit.AspNetCore
{
    /// <summary>管理端统一 JSON 序列化选项（camelCase，中文不转义）。</summary>
    public static class OpsJson
    {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static readonly JsonSerializerOptions NodeOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static string Serialize(object? value) => JsonSerializer.Serialize(value, Options);

        public static JsonNode? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                return JsonNode.Parse(json!);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static string NodeToString(JsonNode? node) => node == null ? "null" : node.ToJsonString(NodeOptions);
    }

    /// <summary>业务方在管理端注册的自定义接口（GET/POST，返回 JSON）。</summary>
    public sealed class OpsKitAdminRegistry
    {
        public sealed class RouteInfo
        {
            public string Method { get; set; } = "GET";

            public string Path { get; set; } = string.Empty;

            public string Description { get; set; } = string.Empty;
        }

        internal sealed class Route
        {
            public string Method = "GET";
            public string Path = string.Empty;
            public string Description = string.Empty;
            public Func<Microsoft.AspNetCore.Http.HttpContext, JsonNode?, System.Threading.Tasks.Task<string?>> Handler = null!;
        }

        readonly Dictionary<string, Route> _routes = new Dictionary<string, Route>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<RouteInfo> Routes
        {
            get
            {
                var list = new List<RouteInfo>();
                foreach (var route in _routes.Values)
                {
                    list.Add(new RouteInfo { Method = route.Method, Path = route.Path, Description = route.Description });
                }

                list.Sort((a, b) =>
                {
                    var cmp = string.CompareOrdinal(a.Path, b.Path);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.Method, b.Method);
                });
                return list;
            }
        }

        /// <summary>注册 GET /admin/api/{path}（path 不含前缀，如 "rooms"）。返回 JSON 文本或对象（自动序列化）。</summary>
        public OpsKitAdminRegistry MapGet(string path, Func<Microsoft.AspNetCore.Http.HttpContext, object?> handler, string description = "")
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            Add("GET", path, description, (ctx, _) => System.Threading.Tasks.Task.FromResult<object?>(handler(ctx)));
            return this;
        }

        /// <summary>注册 POST /admin/api/{path}：body 已解析为 JsonNode（空 body 为 null），返回 JSON 文本或对象。</summary>
        public OpsKitAdminRegistry MapPost(string path, Func<Microsoft.AspNetCore.Http.HttpContext, JsonNode?, object?> handler, string description = "")
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            Add("POST", path, description, (ctx, body) => System.Threading.Tasks.Task.FromResult(handler(ctx, body)));
            return this;
        }

        /// <summary>异步版 MapPost。</summary>
        public OpsKitAdminRegistry MapPostAsync(string path, Func<Microsoft.AspNetCore.Http.HttpContext, JsonNode?, System.Threading.Tasks.Task<object?>> handler, string description = "")
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            Add("POST", path, description, handler);
            return this;
        }

        /// <summary>异步版 MapGet。</summary>
        public OpsKitAdminRegistry MapGetAsync(string path, Func<Microsoft.AspNetCore.Http.HttpContext, System.Threading.Tasks.Task<object?>> handler, string description = "")
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            Add("GET", path, description, (ctx, _) => handler(ctx));
            return this;
        }

        void Add(string method, string path, string description, Func<Microsoft.AspNetCore.Http.HttpContext, JsonNode?, System.Threading.Tasks.Task<object?>> handler)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path required", nameof(path));
            var normalized = path!.Trim().Trim('/');
            var route = new Route
            {
                Method = method,
                Path = normalized,
                Description = description ?? string.Empty,
                Handler = async (ctx, body) =>
                {
                    var result = await handler(ctx, body).ConfigureAwait(false);
                    if (result == null) return "null";
                    if (result is string text)
                    {
                        // 已是 JSON 文本（对象/数组），原样输出；其它字符串按 JSON 字符串返回
                        var trimmed = text.TrimStart();
                        if (trimmed.StartsWith("{") || trimmed.StartsWith("[")) return text;
                        return JsonSerializer.Serialize(text, OpsJson.NodeOptions);
                    }

                    return OpsJson.Serialize(result);
                },
            };
            _routes[method + " " + normalized] = route;
        }

        internal bool TryMatch(string method, string path, out Route route)
        {
            return _routes.TryGetValue(method + " " + path.Trim('/'), out route!);
        }
    }
}
