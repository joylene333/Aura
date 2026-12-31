# Making an installer with obfuscated files

FlowDesk works when its files are obfuscated, as long as some names are kept. This page says which files to obfuscate,
what to keep, and how to check the result before you give the installer to anyone.

## In short

1. Publish the app.
2. Obfuscate **only** `FlowDesk.dll`, `FlowDesk.Agent.dll` and `FlowDesk.Contracts.dll`.
3. Run `FlowDesk --check-build` on the result. It must end with exit code 0.
4. Sign the files, then make the installer.

## 1. Publish

```
dotnet publish src/FlowDesk -c Release -r win-x64 --self-contained -o artifacts/win-x64
```

Use `osx-arm64`, `osx-x64` or `linux-x64` for the others. Do not add `-p:PublishSingleFile=true`: it packs the files into
one program, and the obfuscator can no longer reach them. The installer puts them in one place for the user anyway.

## 2. Obfuscate

| File | Obfuscate it? |
| --- | --- |
| `FlowDesk.dll`, `FlowDesk.Agent.dll`, `FlowDesk.Contracts.dll` | Yes, all three in one go, so that they still fit together |
| `FlowDesk.exe` | No: it only starts `FlowDesk.dll` and has no code of FlowDesk in it |
| Every other `.dll` (Avalonia, Playwright, the .NET files…) | No: they are other people's libraries. They look up their own names while they run, many are signed, and some licences forbid changing them |

**Names to keep.** The messages to the server, the settings file and the tools the model uses go by the names in the code.
Those types carry `[Obfuscation(Exclude = true, ApplyToMembers = true)]`. Most obfuscators follow it by themselves; in some
it is a setting ("honour obfuscation attributes") that has to be on. If yours does not know it, exclude these by hand:

- everything in `FlowDesk.Contracts.dll`
- in the other two files, each type listed in `src/FlowDesk.Agent/KeptNames.cs`, and
  `FlowDesk.Services.SettingsStore/StoredSettings`

Keep the **parameter names** of those types as well.

**Settings of the obfuscator**

- Renaming, hiding strings and changing the control flow are fine.
- Do not merge the files into one, and do not rename the files themselves: the window's pictures and styles are found by
  the file's name.
- Leave out "remove unused code" (trimming, pruning): code that is only reached by name would be removed.
- Protection against debugging or changes makes antivirus programs suspicious of an app that uses the mouse and keyboard.
  Leave it off, unless you need it.
- Keep the obfuscator's map file for each version, away from the installer. Without it, nobody can read the errors in a
  user's log.

## 3. Check

Run this in the folder with the obfuscated files:

| System | Command |
| --- | --- |
| Windows (PowerShell) | `(Start-Process .\FlowDesk.exe --check-build -Wait -PassThru).ExitCode` |
| Mac, Linux | `./FlowDesk --check-build; echo $?` |

- `0`: every name FlowDesk needs is there.
- `1`: the obfuscator renamed something it must keep. The names are printed on a Mac and Linux, and are in FlowDesk's log
  on every system. Exclude them and try again.

Make it a step of your installer build, so a bad build stops there.

The check looks at names only. Before you give a version to users, install it on a test computer, pair it, and run one task
([PRACTICE-GUIDE.md](PRACTICE-GUIDE.md) has some to run).

If such a build reaches a user after all, FlowDesk says so on its connect screen and in its log, instead of only staying
"not connected".

## 4. Sign, then pack

Sign after obfuscating: a signature does not survive a change to the file. On a Mac, sign and notarize the finished
`FlowDesk.app` (`build/macos/make-app.sh` makes it from the publish folder).

## When you change the code

- A new type that is sent, saved as JSON, or used as a tool must carry the attribute and be listed in `KeptNames.cs`. The
  tests in `KeptNamesTests` fail when one is forgotten.
- In `FlowDesk.Contracts`, write a read-only list as `new[] { … }`, not `[…]`. The compiler adds a helper type of the same
  name to each file for the second form, and an obfuscator can mix them up.
