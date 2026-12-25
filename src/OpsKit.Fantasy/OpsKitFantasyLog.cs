using System;
using OpsKit;

namespace OpsKit.Fantasy
{
    /// <summary>把 OpsKit 日志接到 Fantasy 日志（未初始化时回落到控制台）。</summary>
    public static class OpsKitFantasyLog
    {
        public static void BridgeToFantasyLog()
        {
            OpsLog.Info = message =>
            {
                try { global::Fantasy.Log.Info(message); }
                catch { Console.WriteLine(message); }
            };
            OpsLog.Warning = message =>
            {
                try { global::Fantasy.Log.Warning(message); }
                catch { Console.WriteLine(message); }
            };
            OpsLog.Error = message =>
            {
                try { global::Fantasy.Log.Error(message); }
                catch { Console.WriteLine(message); }
            };
        }
    }
}
