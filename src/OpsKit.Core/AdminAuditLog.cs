using System;
using System.Collections.Generic;

namespace OpsKit
{
    /// <summary>一条管理端操作审计记录。</summary>
    public sealed class AdminAuditEntry
    {
        public string Time { get; set; } = string.Empty;

        public string User { get; set; } = string.Empty;

        public string Ip { get; set; } = string.Empty;

        public string Action { get; set; } = string.Empty;

        public string Target { get; set; } = string.Empty;

        public string Args { get; set; } = string.Empty;

        public bool Ok { get; set; }

        public string Message { get; set; } = string.Empty;
    }

    /// <summary>
    /// 管理端写操作审计：内存环形缓冲（默认最近 500 条，供面板/接口查询）+ 同步写日志。
    /// </summary>
    public static class AdminAuditLog
    {
        static readonly object Sync = new object();
        static readonly List<AdminAuditEntry> Entries = new List<AdminAuditEntry>();
        static int _capacity = 500;

        public static int Capacity => _capacity;

        public static void Configure(int capacity)
        {
            if (capacity < 1) capacity = 1;
            lock (Sync)
            {
                _capacity = capacity;
                if (Entries.Count > _capacity)
                {
                    Entries.RemoveRange(0, Entries.Count - _capacity);
                }
            }
        }

        public static void Add(string? user, string? ip, string? action, string? target, string? args, bool ok, string? message)
        {
            var entry = new AdminAuditEntry
            {
                Time = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                User = user ?? string.Empty,
                Ip = ip ?? string.Empty,
                Action = action ?? string.Empty,
                Target = target ?? string.Empty,
                Args = Truncate(args, 2000),
                Ok = ok,
                Message = Truncate(message, 1000),
            };

            lock (Sync)
            {
                Entries.Add(entry);
                if (Entries.Count > _capacity)
                {
                    Entries.RemoveRange(0, Entries.Count - _capacity);
                }
            }

            OpsLog.WriteInfo($"[Admin] audit user={entry.User} ip={entry.Ip} action={entry.Action} target={entry.Target} ok={ok} msg={entry.Message}");
        }

        /// <summary>取最近 limit 条，最新在前。</summary>
        public static List<AdminAuditEntry> Snapshot(int limit)
        {
            lock (Sync)
            {
                var take = Math.Clamp(limit, 1, _capacity);
                take = Math.Min(take, Entries.Count);
                var result = new List<AdminAuditEntry>(take);
                for (var i = Entries.Count - 1; i >= Entries.Count - take; i--)
                {
                    result.Add(Entries[i]);
                }

                return result;
            }
        }

        public static void ClearForTests()
        {
            lock (Sync) Entries.Clear();
        }

        static string Truncate(string? text, int max)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text!.Length <= max ? text : text.Substring(0, max);
        }
    }
}
