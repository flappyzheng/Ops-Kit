using System;

namespace OpsKit
{
    /// <summary>
    /// OpsKit 配置。环境变量统一用 <see cref="EnvPrefix"/> 前缀（默认 OPS_）：
    /// OPS_DRAIN_TIMEOUT_SECONDS / OPS_INSTANCE_ID / OPS_VERSION / OPS_MODE /
    /// OPS_ADMIN_ACCOUNTS / OPS_ADMIN_USER / OPS_ADMIN_PASSWORD / OPS_ADMIN_DISABLE。
    /// 已有项目可设 EnvPrefix = "APP_" 等复用原有变量名。
    /// </summary>
    public sealed class OpsKitOptions
    {
        /// <summary>环境变量前缀（默认 OPS_）。</summary>
        public string EnvPrefix { get; set; } = "OPS_";

        /// <summary>运行模式；未设 {prefix}MODE / MODE 时使用。prod 下管理端未配账号会禁用。</summary>
        public string DefaultMode { get; set; } = "local";

        /// <summary>服务版本（显示在 /version 与指标里）；为空时取 {prefix}VERSION / VERSION / 入口程序集版本。</summary>
        public string? Version { get; set; }

        /// <summary>实例标识；为空时取 {prefix}INSTANCE_ID / POD_NAME / 机器名:进程号。</summary>
        public string? InstanceId { get; set; }

        /// <summary>默认排空超时秒数（可被 {prefix}DRAIN_TIMEOUT_SECONDS 覆盖）。</summary>
        public int DefaultDrainTimeoutSeconds { get; set; } = 120;

        /// <summary>管理端根路径（默认 /admin）。</summary>
        public string AdminPath { get; set; } = "/admin";

        /// <summary>管理端页面标题。</summary>
        public string Title { get; set; } = "OpsKit Admin";

        /// <summary>Basic Auth realm。</summary>
        public string AdminRealm { get; set; } = "OpsKit Admin";

        /// <summary>非生产环境未配置账号时是否回落到内置 admin/admin123。</summary>
        public bool AllowDefaultAdminAccountInNonProd { get; set; } = true;

        public string HealthPath { get; set; } = "/healthCheck";

        public string ReadyPath { get; set; } = "/ready";

        public string VersionPath { get; set; } = "/version";

        public string MetricsPath { get; set; } = "/metrics";

        public string InternalDrainPath { get; set; } = "/internal/drain";

        public string InternalShutdownPath { get; set; } = "/internal/shutdown";

        /// <summary>Prometheus 指标前缀（默认 opskit_）。</summary>
        public string MetricPrefix { get; set; } = "opskit_";

        /// <summary>管理端审计日志内存保留条数。</summary>
        public int AuditCapacity { get; set; } = 500;

        public string ReadEnv(string name)
        {
            return Environment.GetEnvironmentVariable(EnvPrefix + name) ?? string.Empty;
        }

        public string ResolveMode()
        {
            var mode = ReadEnv("MODE");
            if (string.IsNullOrWhiteSpace(mode)) mode = Environment.GetEnvironmentVariable("MODE") ?? string.Empty;
            return string.IsNullOrWhiteSpace(mode) ? DefaultMode : mode.Trim();
        }

        public string ResolveVersion()
        {
            if (!string.IsNullOrWhiteSpace(Version)) return Version!.Trim();

            var fromEnv = ReadEnv("VERSION");
            if (string.IsNullOrWhiteSpace(fromEnv)) fromEnv = Environment.GetEnvironmentVariable("VERSION") ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv.Trim();

            var assembly = System.Reflection.Assembly.GetEntryAssembly();
            return assembly?.GetName().Version?.ToString() ?? "unknown";
        }
    }
}
