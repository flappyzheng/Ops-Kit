using System;
using System.Threading.Tasks;
using Fantasy;
using Fantasy.Tasks;

namespace OpsKit.Fantasy
{
    /// <summary>
    /// Fantasy Scene 线程投递辅助：ServerLifecycle 的 drain handler 等回调在后台线程调用，
    /// 访问 Scene / Entity / FTask 必须在 Scene 线程执行，这里把工作 Post 回场景线程并等待完成。
    /// </summary>
    public static class SceneThread
    {
        /// <summary>
        /// 把 <paramref name="action"/> 投递到 <paramref name="scene"/> 线程执行并等待完成。
        /// 场景为空/已销毁或投递失败、执行异常时调用 <paramref name="onError"/> 并返回 false；
        /// 正常完成返回 true。不会抛出异常。
        /// </summary>
        public static async Task<bool> RunAsync(Scene? scene, Func<FTask> action, Action<Exception>? onError = null)
        {
            if (scene == null || scene.IsDisposed) return false;
            if (action == null) throw new ArgumentNullException(nameof(action));

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            try
            {
                scene.Context.Post(async () =>
                {
                    try
                    {
                        await action();
                        tcs.TrySetResult(true);
                    }
                    catch (Exception e)
                    {
                        onError?.Invoke(e);
                        tcs.TrySetResult(false);
                    }
                });
            }
            catch (Exception e)
            {
                onError?.Invoke(e);
                tcs.TrySetResult(false);
            }

            return await tcs.Task;
        }
    }
}
