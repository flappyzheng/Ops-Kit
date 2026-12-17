using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace OpsKit
{
    public enum AdminAuthResult
    {
        Ok = 0,
        Missing = 1,
        Invalid = 2,
    }

    /// <summary>
    /// 管理端 Basic Auth 配置与校验（从环境变量读取，启动日志打印账号/是否禁用）：
    /// <list type="number">
    /// <item><c>{prefix}ADMIN_ACCOUNTS</c>：<c>user:pass,user2:pass2</c>（也接受分号/换行分隔）</item>
    /// <item><c>{prefix}ADMIN_USER</c> + <c>{prefix}ADMIN_PASSWORD</c></item>
    /// <item>非生产环境未配置时回落到内置 <c>admin/admin123</c>（可通过 <see cref="OpsKitOptions.AllowDefaultAdminAccountInNonProd"/> 关闭）</item>
    /// </list>
    /// 生产环境（mode=prod）未配置账号或 <c>{prefix}ADMIN_DISABLE=1</c> 时管理端禁用（/admin 返回 404）。
    /// </summary>
    public sealed class AdminAuth
    {
        public const string DefaultUser = "admin";

        public const string DefaultPassword = "admin123";

        readonly Dictionary<string, string> _accounts;
        readonly string[] _userNames;

        public bool Disabled { get; }

        public bool IsProd { get; }

        public string Mode { get; }

        public bool UsesDefaultAccount { get; }

        public IReadOnlyList<string> Users => _userNames;

        public string Realm { get; }

        public AdminAuth(bool disabled, bool isProd, string mode, bool usesDefaultAccount, IReadOnlyDictionary<string, string> accounts, string realm)
        {
            Disabled = disabled;
            IsProd = isProd;
            Mode = mode ?? string.Empty;
            UsesDefaultAccount = usesDefaultAccount;
            _accounts = new Dictionary<string, string>(StringComparer.Ordinal);
            if (accounts != null)
            {
                foreach (var pair in accounts) _accounts[pair.Key] = pair.Value;
            }

            _userNames = _accounts.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Realm = string.IsNullOrEmpty(realm) ? "OpsKit Admin" : realm;
        }

        public static AdminAuth FromEnvironment(OpsKitOptions options)
        {
            if (options == null) options = new OpsKitOptions();

            var mode = options.ResolveMode();
            var isProd = string.Equals(mode, "prod", StringComparison.Ordinal);
            var accounts = ParseAccounts(options.ReadEnv("ADMIN_ACCOUNTS"));

            if (accounts.Count == 0)
            {
                var user = options.ReadEnv("ADMIN_USER");
                var pass = options.ReadEnv("ADMIN_PASSWORD");
                if (!string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(pass))
                {
                    accounts[user] = pass;
                }
            }

            var disabled = options.ReadEnv("ADMIN_DISABLE") == "1";
            var usesDefault = false;

            if (accounts.Count == 0 && !disabled)
            {
                if (isProd)
                {
                    disabled = true;
                }
                else if (options.AllowDefaultAdminAccountInNonProd)
                {
                    accounts[DefaultUser] = DefaultPassword;
                    usesDefault = true;
                }
                else
                {
                    disabled = true;
                }
            }

            return new AdminAuth(disabled, isProd, mode, usesDefault, accounts, options.AdminRealm);
        }

        /// <summary>解析 <c>user:pass,user2:pass2</c>；空/非法条目跳过。</summary>
        public static Dictionary<string, string> ParseAccounts(string? text)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(text)) return result;

            foreach (var raw in text!.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var entry = raw.Trim();
                var colon = entry.IndexOf(':');
                if (colon <= 0 || colon == entry.Length - 1) continue;

                var user = entry.Substring(0, colon).Trim();
                var pass = entry.Substring(colon + 1);
                if (user.Length == 0 || pass.Length == 0) continue;
                result[user] = pass;
            }

            return result;
        }

        /// <summary>校验 <c>Authorization: Basic ...</c> 头；成功时返回账号名。</summary>
        public AdminAuthResult Authenticate(string? authorizationHeader, out string user)
        {
            user = string.Empty;
            if (string.IsNullOrWhiteSpace(authorizationHeader)) return AdminAuthResult.Missing;

            var header = authorizationHeader!.Trim();
            if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return AdminAuthResult.Invalid;

            string decoded;
            try
            {
                decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header.Substring(6).Trim()));
            }
            catch (FormatException)
            {
                return AdminAuthResult.Invalid;
            }

            var colon = decoded.IndexOf(':');
            if (colon <= 0) return AdminAuthResult.Invalid;

            var inputUser = decoded.Substring(0, colon);
            var inputPass = decoded.Substring(colon + 1);

            if (!_accounts.TryGetValue(inputUser, out var expected)) return AdminAuthResult.Invalid;
            if (!FixedTimeEquals(expected, inputPass)) return AdminAuthResult.Invalid;

            user = inputUser;
            return AdminAuthResult.Ok;
        }

        static bool FixedTimeEquals(string a, string b)
        {
            using var sha = SHA256.Create();
            var hashA = sha.ComputeHash(Encoding.UTF8.GetBytes(a));
            var hashB = sha.ComputeHash(Encoding.UTF8.GetBytes(b));
            return CryptographicOperations.FixedTimeEquals(hashA, hashB);
        }

        public string Describe()
        {
            if (Disabled) return "disabled";
            if (UsesDefaultAccount) return "default(admin/admin123)";
            return string.Join(",", _userNames);
        }
    }
}
