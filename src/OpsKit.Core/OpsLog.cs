using System;

namespace OpsKit
{
    /// <summary>
    /// 轻量日志出口：默认写 Console；接入 ASP.NET Core / NLog / Serilog 时设置 Info/Warning/Error 即可。
    /// 日志回调抛异常不会影响业务。
    /// </summary>
    public static class OpsLog
    {
        public static Action<string>? Info { get; set; }

        public static Action<string>? Warning { get; set; }

        public static Action<string>? Error { get; set; }

        public static void WriteInfo(string message)
        {
            try
            {
                (Info ?? DefaultInfo)(message);
            }
            catch
            {
                // 日志失败不能影响业务
            }
        }

        public static void WriteWarning(string message)
        {
            try
            {
                (Warning ?? DefaultWarning)(message);
            }
            catch
            {
            }
        }

        public static void WriteError(string message)
        {
            try
            {
                (Error ?? DefaultError)(message);
            }
            catch
            {
            }
        }

        static void DefaultInfo(string message) => Console.WriteLine(message);

        static void DefaultWarning(string message) => Console.WriteLine("[WARN] " + message);

        static void DefaultError(string message) => Console.Error.WriteLine("[ERROR] " + message);
    }
}
