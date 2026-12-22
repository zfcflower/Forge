<div align="center">

<img src="src/Forge.App/Assets/forge.png" width="72" height="72" alt="FORGE">

<h1>FORGE</h1>

<p><strong>一个从窗口边框到调度内核都由 C# 写成的桌面编码 Agent Harness。</strong></p>

<p>中文 · <a href="README.md">English</a></p>

</div>

FORGE 把大模型编码 Agent 放回它本该待的位置：会话、隔离的 Git 工作区、工具、子 Agent、项目规格、编辑器、终端、评审与 PR 串在同一个桌面应用里。它是原生、跨平台的桌面程序——C# 15 / .NET 11，界面用 Avalonia，主程序按 Windows、macOS、Linux 分别 Native AOT 发布——不是给 shell 套一层聊天窗口。冷启动到出窗口约 170 ms（我们实测的那台机器），不背 Python、Node 或系统 .NET 运行时。FORGE 自己就是一个 vibe coding 项目。
<div align="center"><img src="forge.png"></div>
## 特点

- **codemode 优先** —— 一段脚本顶得上一串工具调用。
- **一个任务，一个工作区** —— 每个会话一棵独立 Git worktree，这棵 worktree 就是沙箱。
- **C# 就是脚本语言** —— 高性能脚本加单文件应用，不背 Python、Node 或系统运行时。
- **规格是事实依据** —— 规则由行为测试、端到端测试与混合测试看守。
- **扩展交给 Agent 写** —— 说一声就能定义新的工具或插件，主程序不用重新编译。
- **任务自己按时跑** —— 定时任务不用你守着。
- **是工作台，不是聊天框** —— 能直接改代码的编辑器，评审也直接落在代码上。
- **模型自己带** —— 提供商随意换，外部 Agent 用 ACP 接入。
- **一个面板看全局** —— 待办、评审与规格收在一起。
- **Git 管得省心** —— 逐文件看差异，合入前有人工确认。

## 开始使用

构建或发布需要 .NET 11 SDK；发布后的应用不需要另行安装 .NET 运行时。主程序是 Native AOT，随包的 `worker/` 目录是一份自包含的 C# worker，负责执行 `run_code` 与声明式 C# 插件（`[Plugin]`、`[PluginTool]`、`[PluginCommand]`）。

```bash
git clone <本仓库>
cd forge
dotnet publish src/Forge.App -c Release
```

开发时先构建 worker，使 `run_code` 与插件可用：

```powershell
$env:FORGE_RUN=1
dotnet build src/Forge.ClrWorker
dotnet run --project src/Forge.App
```

主要目标平台是 Windows；Linux 的路径在 WSL2 上实测过；macOS 的代码路径已经存在，但还没在真机上验证。目前没有安装器，也没有签名——构建产物就是一个直接运行的目录。

开发约定见 [AGENTS.md](AGENTS.md)。

## 致谢

FORGE 大半是把别人的工作重新摆了一遍。谢谢 Avalonia 团队、Sébastien Ros、Microsoft 背后做 Fluent 图标、vscode-textmate 与 agent-framework 的团队、TextMate bundle 与语法的作者们、CodeAlta 的贡献者，以及依赖树里每一个包的维护者——让它感觉很快的那些部分是他们写的。

精确到提交、版权行与许可证全文的署名，在代码旁边的 `src/**/THIRD_PARTY_NOTICES.md` 里。

## 许可证

MIT，见 [LICENSE.txt](LICENSE.txt)。
