# FOLIO

Local-first Windows 10/11 desktop media organisation application built on `.NET 10` (`net10.0-windows10.0.19041.0`) and `WinUI 3` (Windows App SDK).

## Context Specifications

- [PRD.md](./PRD.md) — Product requirements, constraints, acceptance criteria, and open questions
- [Architecture.md](./Architecture.md) — System architecture, data models, security controls, and approved NuGet stack
- [Rules.md](./Rules.md) — Mandatory engineering, security, privacy, data integrity, and UI rules
- [Design.md](./Design.md) — Light-table visual system, tokens, component specs, accessibility, and motion rules
- [Task.md](./Task.md) — Active Sprint 1 plan and checklist

## Environment Prerequisites

- Windows 10 (build `19041` / 2004+) or Windows 11 (`x64` or `arm64`)
- `.NET 10 SDK` (`10.0.102`+)
- Windows 10/11 SDK (`10.0.19041.0`+ / `10.0.26100.0`)
- NuGet access for initial restore (subsequent builds enforce `packages.lock.json` via `RestoreLockedMode=true`)

## Build & Test Commands

```powershell
# Restore packages and generate/validate lockfiles
dotnet restore Folio.sln

# Build x64 Debug/Release with zero warnings tolerated
dotnet build Folio.sln -p:Platform=x64

# Run all unit, integration, and security tests
dotnet test Folio.sln -p:Platform=x64
```
