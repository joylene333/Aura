# Aura

A cross-platform desktop application built with **C#**, **.NET 10** and **Avalonia UI**, following the **MVVM** pattern.

## Tech stack

- [.NET 10](https://dotnet.microsoft.com/) (LTS)
- [Avalonia UI 12](https://avaloniaui.net/) with the Fluent theme
- [CommunityToolkit.Mvvm](https://learn.microsoft.com/dotnet/communitytoolkit/mvvm/) for observable properties and commands

## Getting started

Prerequisites: the [.NET 10 SDK](https://dotnet.microsoft.com/download) (Visual Studio 2026, JetBrains Rider or VS Code with C# Dev Kit all work).

```bash
git clone https://github.com/joylene333/Aura.git
cd Aura
dotnet run --project src/Aura
```

To build a release:

```bash
dotnet build -c Release
```

## Project structure

```
Aura/
├── Aura.sln
├── global.json              # Pins the .NET SDK version
└── src/
    └── Aura/
        ├── Aura.csproj
        ├── Program.cs       # Entry point and AppBuilder setup
        ├── App.axaml(.cs)   # Application, theme and startup window
        ├── ViewLocator.cs   # Maps FooViewModel → FooView by convention
        ├── ViewModels/      # View models (ObservableObject based)
        └── Views/           # Avalonia XAML views
```

## Conventions

- Every view model derives from `ViewModelBase`.
- A view named `FooView` in `Aura.Views` is picked automatically for `FooViewModel` in `Aura.ViewModels`.
- Compiled bindings are on by default: set `x:DataType` on each view.
