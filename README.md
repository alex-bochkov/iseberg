> **A note of thanks**
>
> [Adam Driscoll](https://github.com/adamdriscoll) had the original idea for Iseberg and wrote [the first version](https://github.com/adamdriscoll/iseberg). Thank you, Adam, for sharing your work with the community and making this fork possible.
>
> **About this fork**
>
> I'm simply an Iseberg user with a few ideas and a lot of curiosity. I described the changes I had in mind, and **Astra 6.3** handled the rewrite. I didn't write a single line of code. 

# Iseberg

[![Windows build and tests](https://github.com/alex-bochkov/iseberg/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/alex-bochkov/iseberg/actions/workflows/build.yml?query=branch%3Amain)

Iseberg is a desktop editor and debugger for **PowerShell 7** with the familiar layout of Windows PowerShell ISE. Write a script in the editor, run a few lines with **F8**, then inspect the results in the console below. The Commands pane lets you look up a cmdlet, fill in its parameters, and preview the command before running it.

[Install on Windows](#install-a-package) · [Try a script](#your-first-script) · [Keyboard shortcuts](#keyboard-shortcuts) · [Run from source](#run-from-source) · [User guide](docs/user-guide.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/iseberg-dark.png">
  <img src="docs/images/iseberg.png" alt="Iseberg showing a PowerShell script above its console output and the Sort-Object command form on the right">
</picture>

## Getting started

### Install a package

For most Windows x64 users, **choose the full build**. It includes PowerShell and the .NET runtime.

1. Sign in to GitHub and open [Windows builds on main](https://github.com/alex-bochkov/iseberg/actions/workflows/build.yml?query=branch%3Amain).
2. Choose a successful run and scroll to **Artifacts**. Download the artifact ending in `-win-x64` and extract it.
3. Choose the installer or portable ZIP inside the extracted folder.

| Package | How to use it |
| --- | --- |
| **MSI installer** | Run the installer with administrator approval. Start Iseberg from the Start menu or run `pwsh_ise` in a new terminal. |
| **Portable ZIP** | Extract the inner ZIP to a folder you can write to. Keep the files together and launch `Iseberg.exe`. |
| **Compact ZIP** | Download the separate `-win-x64-compact` artifact and extract the ZIP inside it. Requires [x64 PowerShell 7.6.11 or a later 7.6.x patch](docs/development.md#compact-single-file-distribution). |

The MSI also lets you [open scripts from a terminal](docs/user-guide.md#command-line-launch). Opening a file does not run it.

Build artifacts expire. If a download is unavailable, check [Releases](https://github.com/alex-bochkov/iseberg/releases) or [run from source](#run-from-source). Windows packages are unsigned, so your organization's software policy may restrict installation.

### Your first script

Press **Ctrl+N**, paste these three lines, select them all, and press **F8**.

```powershell
$limitMs = 80
$latencyMs = 44, 92, 36, 78
$latencyMs | Where-Object { $_ -gt $limitMs }
```

The console prints `92`, the only response time above 80 ms. Now enter `$limitMs = 40` in the console. Return to the editor, click anywhere on the last line to clear the selection, and press **F8** again. You should see `44`, `92`, and `78`.

The editor and console share a PowerShell session. **Ctrl+N** opens another script in that session. **Ctrl+T** starts a separate session with its own variables, loaded modules, and working directory.

> **Before running a script**, review what it does. Iseberg runs code with your account's permissions. Windows execution policy applies, and [PowerShell profiles](docs/user-guide.md#profiles) are opt-in.

## Working in Iseberg

- **Choose results interactively.** Pipe objects to [`Out-GridView -PassThru`](docs/user-guide.md#selecting-results) to filter, sort and return the selected objects to PowerShell.
- **Run a saved script with inputs.** Choose [Tools > Run with Parameters](docs/user-guide.md#run-with-parameters) to review the target and save reusable values. Choose [Run in Terminal](docs/user-guide.md#interactive-native-applications) for programs that read raw keystrokes.
- **Debug a script.** Save it, press **F9** on a line, then **F5** to run. When execution pauses, inspect [variables, watches, and the call stack](docs/user-guide.md#variables-watches-and-call-stack).
- **Find syntax errors.** Select the error count in the status bar to jump to the next problem, even inside folded code.
- **Work on a remote machine.** Choose **File > New Remote PowerShell Tab** to [connect over SSH or WSMan](docs/user-guide.md#remoting), edit remote files, and debug in that session.
- **Recover unsaved work.** Iseberg keeps [recovery copies](docs/user-guide.md#unsaved-recovery) separate from saved files and checks for [external changes](docs/user-guide.md#external-changes-and-save-conflicts) before overwriting a script.
- **Customize the editor.** Choose a [theme](docs/user-guide.md#choosing-a-theme), create [snippets](docs/user-guide.md#snippets), or add menus using the [supported subset of `$psISE`](docs/ise-compatibility.md).

## Keyboard shortcuts

| Action | Shortcut |
| --- | --- |
| New, open, or save a script | Ctrl+N, Ctrl+O, Ctrl+S |
| Open or close a PowerShell tab | Ctrl+T, Ctrl+Shift+W |
| Run the script or continue debugging | F5 |
| Run the selection or current line | F8 |
| Stop execution | Ctrl+Break or Shift+F5 |
| Toggle a breakpoint | F9 |
| Step over, into, or out | F10, F11, Shift+F11 |
| Show completions or insert a snippet | Ctrl+Space, Ctrl+J |
| Find, replace, or go to a line | Ctrl+F, Ctrl+H, Ctrl+G |
| Focus the editor or console | Ctrl+I, Ctrl+D |

See the [full shortcut reference](docs/user-guide.md#workbench-and-keyboard-shortcuts) for pane layouts, printing, and debugger controls.

## Run from source

Automated packages target Windows x64. You can build the desktop app on [Windows, Linux, or macOS](docs/development.md#platform-support) with Git and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/alex-bochkov/iseberg.git
cd iseberg
dotnet run --project src/Iseberg
```

The standard build includes PowerShell. To open a script at startup, use `dotnet run --project src/Iseberg -- ./example.ps1`.

## Development

Run the Release build and tests from the repository root. The remoting tests need `pwsh` on `PATH` and use local named pipes.

```powershell
dotnet build Iseberg.slnx -c Release
dotnet test Iseberg.slnx -c Release --no-build
```

- [Development guide](docs/development.md) covers prerequisites, packaging, runtime checks, and release builds.
- [Architecture](docs/architecture.md) explains how the desktop app, editor, and PowerShell engine fit together.
- [Editor hosting](docs/editor-hosting.md) and the [sample host](examples/EditorHost/README.md) show how to embed the Avalonia editor without loading PowerShell.
- [Workbench hosting](docs/nuget-hosting.md) covers embedding the full workbench or using its PowerShell engine in another application.
- [Engineering review](docs/engineering-review.md) documents changes in this fork, benchmarks, and remaining validation work.

## License

[MIT License](LICENSE) · Copyright (c) 2026 Adam Driscoll.
