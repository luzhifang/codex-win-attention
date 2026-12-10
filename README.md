# Codex Win Attention

在 Windows Terminal 的 WSL2 标签页中使用 Codex CLI 时，用静音卡片提醒授权、回合结束、压缩完成和交互式提问。卡片出现在 Windows 桌面右下角，不会抢走正在使用的窗口焦点。左键点击回到来源标签页，右键关闭卡片。

同一 Codex 会话中的同类事件更新原卡片。不同会话或不同类事件可以同时显示，最多显示四张卡片，多出的提醒会折叠。卡片最多保留 30 分钟。已定位的后台会话可以闪烁任务栏图标和显示角标，手动返回来源标签页后会清除这类提醒。

## 安装

需要 Windows 10/11、Windows Terminal、启用了 Windows 程序互操作的 WSL2，以及 WSL 中的 `python3` 和 Codex CLI。当前在 Codex CLI `0.175.0` 上验证。首次触发会用 Windows 自带的 .NET Framework C# 编译器构建通知宿主，之后重用编译产物。无须管理员权限或额外的 Python 包。

在 WSL 的终端执行以下命令。Codex 会直接从 GitHub 获取插件，无须手动克隆仓库。

```sh
codex plugin marketplace add luzhifang/codex-win-attention
codex plugin add codex-win-attention@codex-win-attention
```

如果之前用本地路径添加过同名市场，先运行 `codex plugin marketplace remove codex-win-attention`，再执行上面的安装命令切换到 GitHub。开发时也可以从本仓库根目录注册本地市场。

```sh
codex plugin marketplace add "$PWD"
codex plugin add codex-win-attention@codex-win-attention
```

重新启动 Codex CLI，在 `/hooks` 中检查并信任四个来自该插件的 Hook。管理策略启用 `allow_managed_hooks_only = true` 时，插件 Hook 会被跳过，须由管理员部署对应的受管 Hook。若 Codex 的内置终端通知和卡片重复出现，可在 `/config` 中关掉内置通知。

## 更新

退出正在运行的 Codex CLI，在 WSL 中运行以下命令，然后重新打开 Codex。

```sh
codex plugin marketplace upgrade codex-win-attention
```

该命令会拉取 GitHub 默认分支的新提交，并刷新已安装的插件。随插件发布的 Hook、通知脚本和 WPF 功能都会一起更新。WPF 源码有改动时，下一次触发通知会自动编译并启动新版宿主，桌面上已有的旧卡片会按原来的生命周期消失。

更新后用 `/hooks` 检查新加或变更的 Hook，按提示信任。若新功能需要新版 Codex CLI 或额外系统依赖，需要另外更新或配置。用 `codex plugin marketplace list` 可以确认安装源是否指向 GitHub。

## 测试

先在 Windows Terminal 的 WSL 标签页中直接显示两张卡片：

```sh
printf '%s\n' '{"hook_event_name":"Stop","cwd":"/tmp/中文项目","session_id":"demo","last_assistant_message":"第一张卡片，测试中文摘要。"}' |
  python3 scripts/notify.py --demo
printf '%s\n' '{"hook_event_name":"PostCompact","cwd":"/tmp/中文项目","session_id":"demo","trigger":"manual"}' |
  python3 scripts/notify.py --demo
```

切到其他标签页或其他窗口。确认两张卡片层叠，点击其中一张后 Windows Terminal 回到来源标签页，且可以直接输入。验收多窗口时，打开第二个 Windows Terminal 窗口再重复。

| 事件 | 触发方法 | 覆盖范围 |
| --- | --- | --- |
| 授权 `PermissionRequest` | 使用 `codex -s workspace-write -a on-request`，让 Codex **以需授权的方式**运行无副作用的 `true`，等到授权对话框出现 | Codex 交给此 Hook 的授权路径。自动放行的命令没有授权请求。审批由 Codex 界面处理 |
| 回合结束 `Stop` | 请 Codex 只回复“测试完成”，等本轮结束 | 标记回合结束。普通文本回复中的提问也会随回合结束提醒 |
| 压缩完成 `PostCompact` | 在有几轮消息的会话执行 `/compact` | 区分手动和自动压缩，自动压缩由 Codex 的上下文阈值触发 |
| 交互式确认 `PreToolUse` | 切到 Plan 模式，让 Codex 使用 `request_user_input` 提供一个两选项问题 | 命中该工具调用时提醒。普通文本提问沿用 `Stop`；Codex 界面自身的确认、MCP elicitation 以及异步问题可能走独立路径 |

如果必须覆盖独立确认路径，可以在所使用的客户端直接保留该类原生提醒，或由自有 app-server 客户端监听相应的结构化请求，例如 `item/tool/requestUserInput` 和 `mcpServer/elicitation/request`。普通文本回复继续用 `Stop` 覆盖，无须按标点猜测是否在等待确认。

## 定位与排错

- 每次事件由 `${PLUGIN_ROOT}` 下的 Hook 脚本读取 stdin JSON。脚本只向本机 Windows 进程传递截断后的 UTF-8 摘要和定位数据，其中可能包含会话回复的片段。插件不使用网络。
- 定位时短暂为来源 TTY 写入 Windows Terminal 的 `OSC 9;4` 进度标记，再通过 UI Automation 找到它对应的标签页。进度圈可能闪一下。已有进度的数值会尽量恢复，UI Automation 未提供的警告或错误状态可能还原为普通进度。
- 进度标记无法匹配时（例如 Codex 使用共享后台服务，或 tmux 拦截转义序列），插件按会话 ID 从当前 `CODEX_HOME` 的会话索引读取名称，并尝试匹配 Windows Terminal 标签页标题。标题含会话名称且只有一个匹配时，可以跳回对应标签页。可用 Codex 的 `/rename` 给会话设置简短且唯一的名称。
- 会话没有名称、标题被覆盖或有多个匹配时，如果系统中只有一个 Windows Terminal 窗口，卡片提供窗口级跳转。分屏环境按标签页定位，窗格级焦点取决于 Windows Terminal 暴露的控件。Windows 的前台切换规则也可能阻止激活。
- 用 `/hooks` 检查信任状态。启动失败时看插件数据目录中的 `notify.log`，编译失败再查看 Windows 端的 `%LOCALAPPDATA%\codex-win-attention\build.log`。
- Windows 端 `%LOCALAPPDATA%\codex-win-attention\host.log` 记录 `progress(N)`（进度标记匹配）、`title`（会话标题匹配）、`single-window`（只找到唯一窗口）、`unresolved`（未定位）及 `focus` 结果。宿主崩溃时查看同目录的 `error.log`。
- 卡片由 WPF 窗口绘制，独立于 Windows 通知中心和系统勿扰设置。触发时不会播放提示音。

WPF 卡片和标签页定位改编自 [claude-win-attention](https://github.com/luzhifang/claude-win-attention)，保留其 MIT 许可证。
