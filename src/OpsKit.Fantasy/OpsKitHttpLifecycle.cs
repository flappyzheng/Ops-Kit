using System;
using Fantasy;
using Fantasy.Assembly;
using Fantasy.Network.HTTP;
using Fantasy.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpsKit;
using OpsKit.AspNetCore;

namespace OpsKit.Fantasy
{
    /// <summary>
    /// Fantasy Web（HTTP）场景接入 OpsKit 的 HttpLifecycle 基类：
    /// 自动调用 <c>application.UseOpsKit(options, registry => RegisterAdmin(registry, scene))</c>，
    /// 提供 /admin 管理端、/healthCheck /ready /version /metrics、/internal/drain /internal/shutdown。
    ///
    /// 使用方只需继承本类：
    /// <list type="bullet">
    /// <item><see cref="CreateOptions"/>：返回进程级 OpsKitOptions（返回 null 则沿用 Start 前已 Configure 的配置）；</item>
    /// <item><see cref="RegisterAdmin"/>：往管理端注册业务接口（/admin/api/xxx）。</item>
    /// </list>
    /// </summary>
    public abstract class OpsKitHttpLifecycle : HttpLifecycle
    {
        /// <summary>返回本次 OpsKit 配置；null 表示复用启动时已 <c>ServerLifecycle.Configure</c> 的配置。</summary>
        protected virtual OpsKitOptions? CreateOptions() => null;

        /// <summary>注册业务管理接口（Web 场景线程执行）。</summary>
        protected abstract void RegisterAdmin(OpsKitAdminRegistry registry, Scene webScene);

        protected override async FTask OnConfigureServices(Scene scene, WebApplicationBuilder builder, IMvcBuilder mvcBuilder)
        {
            await FTask.CompletedTask;
        }

        protected override async FTask OnConfigureApplication(Scene scene, WebApplication application)
        {
            application.UseOpsKit(CreateOptions(), registry => RegisterAdmin(registry, scene));
            await FTask.CompletedTask;
        }
    }
}
