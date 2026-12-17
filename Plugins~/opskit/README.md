# OpsKit AI Skills

给 AI 编码助手用的 OpsKit 技能包，让任意 Agent 装上后能直接把 OpsKit 接入任意 .NET 服务：管理端 `/admin`、健康探针、Prometheus 指标、优雅发布（排空/停流）、K8s 滚动/蓝绿模板与运维脚本。适用于任何支持 `SKILL.md`（Agent Skills）的工具：Claude Code、Codex、Cursor、GitHub Copilot 等。

## 包含的 Skill

| Skill | 作用 |
| --- | --- |
| `opskit` | OpsKit 完整知识：一行 `app.UseOpsKit()` 接入、`ServerLifecycle` 生命周期状态机与排空回调、`SIGTERM/SIGINT` 处理、`/healthCheck` `/ready` `/version` `/metrics` `/internal/drain` `/admin` 接口、管理端 Basic Auth 与审计、自定义管理接口注册、业务 Prometheus Gauge、Dockerfile/K8s 滚动与蓝绿模板、发布/运维/冒烟脚本、排错 |

## 方式一：让 AI 自动安装（推荐）

把下面这句话原样发给任意 AI 助手：

> 按照 https://github.com/flappyzheng/Ops-Kit/blob/main/Plugins~/opskit/README.md 里的说明，帮我安装 OpsKit 的 AI skill。

AI 会自行：拉取 `Plugins~/opskit/skills/opskit/`（`SKILL.md` + `references/`）→ 先问你是装到项目级还是用户级 → 删除同名旧版本 → 复制到对应 skills 目录 → 告诉你安装路径和是否需要重启。装好后不需要手动调用 skill，直接提 OpsKit / 优雅发布 / 管理端就会自动触发。

## 方式二：手动安装

下载仓库 ZIP（Code → Download ZIP）解压，或 sparse checkout 只拿技能目录：

```bash
git clone --depth 1 --filter=blob:none --sparse https://github.com/flappyzheng/Ops-Kit.git
cd Ops-Kit
git sparse-checkout set "Plugins~/opskit/skills"
```

把 `Plugins~/opskit/skills/opskit`（整个文件夹）复制到你的工具 skills 目录：

| 工具 | 项目级 | 用户级（所有项目） |
| --- | --- | --- |
| Claude Code | `<项目>/.claude/skills/` | `~/.claude/skills/` |
| Codex | — | `~/.codex/skills/` |
| Cursor | `<项目>/.cursor/skills/` | 同时读取 `~/.claude/skills/`、`~/.codex/skills/` |
| GitHub Copilot | `<项目>/.github/skills/` | `~/.copilot/skills/` |

安装后目录应为 `skills/opskit/SKILL.md` 和 `skills/opskit/references/*.md`。重启工具生效。

## 更新

重新拉取/下载本仓库 → 删除旧的 `opskit` 文件夹 → 复制新的进去 → 重启工具。

## 装好后怎么用（直接说需求）

- “给这个 .NET 服务加上管理端和 /healthCheck /ready /version /metrics，一行接入。”
- “帮我做优雅发布：收到 SIGTERM 或 K8s preStop 先摘流、通知在线玩家、刷盘，再退出。”
- “管理端加一个查询在线人数 / 踢人 / 发奖的接口，并记审计。”
- “生成 K8s 滚动发布和蓝绿发布 YAML，带 preStop 排空和 Prometheus 告警规则。”
- “生产环境管理端没配账号 / 返回 404 / 401，帮我排查。”

## 本仓库里的 OpsKit 本体

- `src/OpsKit.Core`（netstandard2.1，零依赖）：生命周期、鉴权、审计、指标；
- `src/OpsKit.AspNetCore`（net10.0）：一行 `UseOpsKit()` 中间件 + 内嵌管理端页面；
- `deploy/`：Dockerfile 模板、K8s 滚动/蓝绿清单、Prometheus 规则、CI 示例、运维/发布/冒烟脚本；
- `samples/MinimalServer`：最小可运行示例；`tests/OpsKit.Verify`：自测。
