<div align="center">

<img src="src/Forge.App/Assets/forge.png" width="72" height="72" alt="FORGE">

<h1>FORGE</h1>

<p><strong>A desktop coding-agent harness, written in C# from the window chrome down.</strong></p>

<p>English · <a href="README.zh-CN.md">中文</a></p>

</div>

FORGE puts a large language model coding agent inside the rest of the job: sessions, isolated Git workspaces, tools, subagents, project specs, an editor, a terminal, review and pull requests. It is a native, cross-platform desktop application — C# 15 on .NET 11, Avalonia for the UI, published with Native AOT for Windows, macOS and Linux — not a chat window wrapped around a shell. It opens on a cold start in roughly 170 ms on the machine we measure on, and carries no Python, Node or system .NET runtime. FORGE is itself a vibe coding project in the plain sense.
<div align="center"><img src="forge.png"></div>
## Features

- One task, one workspace
- The sandbox is the workspace
- C# is the scripting language
- The spec is the ground truth
- Nothing merges unseen
- Subagents that keep working
- Long sessions that stay sharp
- Extend it without rebuilding it
- Work that runs on its own
- A workbench, not a chat box
- Bring your own model

## Getting started

Building or publishing requires the .NET 11 SDK; the published app needs no separately installed .NET runtime. The main program is Native AOT, and the self-contained C# worker under `worker/` runs `run_code` and declarative C# plugins (`[Plugin]`, `[PluginTool]`, `[PluginCommand]`).

```bash
git clone <this repository>
cd forge
dotnet publish src/Forge.App -c Release
```

For development (build the worker first so `run_code` and plugins are available):

```powershell
$env:FORGE_RUN=1
dotnet build src/Forge.ClrWorker
dotnet run --project src/Forge.App
```

Windows is the primary target; the Linux paths are exercised under WSL2; the macOS code paths exist but are not yet verified on hardware. There is no installer or code signing yet — the build produces a directory you run.

Development rules live in [AGENTS.md](AGENTS.md).

## Acknowledgments

FORGE is mostly other people's work, rearranged. Thank you to the Avalonia team, to Sébastien Ros, to the Microsoft teams behind Fluent's icons, vscode-textmate and agent-framework, to the TextMate bundle and grammar authors, to the CodeAlta contributors, and to the maintainers of every package in the dependency tree — the parts that make this feel instant are theirs.

Exact attribution — files, commits, copyright lines and license texts — lives next to the code that needs it, in the `THIRD_PARTY_NOTICES.md` files under `src/`.

## License

MIT. See [LICENSE.txt](LICENSE.txt).
