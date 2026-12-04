<div align="center">

<img src="src/Forge.App/Assets/forge.png" width="72" height="72" alt="FORGE">

<h1>FORGE</h1>

<p><strong>一个从窗口边框到调度内核都由 C# 写成的桌面编码 Agent Harness。</strong></p>

<p>中文 · <a href="README.md">English</a></p>

</div>

![FORGE 工作台](Docs/images/workbench-cn.png)

FORGE 把大模型编码 Agent 放回它本该待的位置：会话、隔离的 Git 工作区、工具、子 Agent、项目规格、编辑器、终端、评审与 PR 串在同一个桌面应用里。它是原生、跨平台的桌面程序——C# 15 / .NET 11，界面用 Avalonia，主程序按 Windows、macOS、Linux 分别 Native AOT 发布——不是给 shell 套一层聊天窗口。冷启动到出窗口约 170 ms（我们实测的那台机器），不背 Python 或 Node 运行时。FORGE 自己就是一个 vibe coding 项目。

## 特点

- 一个任务，一个工作区
- 工作区沙箱：边界就是这棵 worktree
- C# 就是脚本语言
- 规格是事实依据
- 没读过的东西合不进去
- 子 Agent 不堵住父 Agent
- 长会话不失忆
- 扩展不用重新编译主程序
- 定时任务不用你守着
- 是工作台，不是聊天框
- 模型自己带

## 开始使用

需要 .NET 11 SDK，扩展宿主另需 .NET 11 运行时（主程序本身不需要）。

```bash
git clone <本仓库>
cd forge
dotnet publish src/Forge.App -c Release
```

开发时运行：

```powershell
$env:FORGE_RUN=1
dotnet run --project src/Forge.App
```

主要目标平台是 Windows；Linux 的路径在 WSL2 上实测过；macOS 的代码路径已经存在，但还没在真机上验证。目前没有安装器，也没有签名——构建产物就是一个直接运行的目录。

接下来读：

- [功能总览](Docs/README.md)
- [架构](architecture.md)
- [目标与需求](goal-and-requirements.md)
- [开发约定](AGENTS.md)
- [已知缺口与限制](Docs/14-limitations.md)

## 致谢

FORGE 大半是把别人的工作重新摆了一遍。谢谢 Avalonia 团队、Sébastien Ros、Microsoft 背后做 Fluent 图标、vscode-textmate 与 agent-framework 的团队、TextMate bundle 与语法的作者们、CodeAlta 的贡献者，以及依赖树里每一个包的维护者——让它感觉很快的那些部分是他们写的。

精确到提交、版权行与许可证全文的署名，在代码旁边的 `src/**/THIRD_PARTY_NOTICES.md` 里。

## 许可证

MIT，见 [LICENSE.txt](LICENSE.txt)。
