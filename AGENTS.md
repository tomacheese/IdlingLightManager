# AGENTS.md

## Language

- Deliverables are written in **English**: commit messages, PR/Issue titles and bodies, review comments, code comments, XML doc comments, and documentation.
- Exceptions kept as-is: runtime log messages, validation messages and UI labels that are already in Japanese (user-facing strings, not comments), quotations, technical identifiers, external text and generated files.
- Do not rewrite Git history to change language.

## Overview

IdlingLightManager is a Windows tray-resident application that watches keyboard/mouse idle time and turns an IoT light ON/OFF through an HTTP API. It turns the light OFF once the machine has been idle past a threshold, turns it back ON when activity resumes, and turns it OFF on OS sleep/hibernate, shutdown and logoff. Built on .NET 10 Windows Forms with the Generic Host.

## Platform

- **Windows-only.** Uses WinForms and Win32 P/Invoke (`user32.dll` `GetLastInputInfo`), so builds/publishes must run on Windows. CI uses `windows-latest`.
- Target framework `net10.0-windows`; C# `LangVersion` 14, `Nullable` and `ImplicitUsings` enabled.

## Development commands

The solution file is `IdlingLightManager.slnx` (XML-based solution format).

- Restore: `dotnet restore IdlingLightManager.slnx`
- Build (Release): `dotnet build IdlingLightManager.slnx /p:Configuration=Release`
- Publish (self-contained single-file win-x64, output to `publish/`): `dotnet publish IdlingLightManager.slnx -p:PublishProfile=Publish`
- Test: `dotnet test IdlingLightManager.slnx` (xUnit project `IdlingLightManager.Tests`, `net10.0-windows`, referencing the app through `InternalsVisibleTo`; CI runs it between build and publish; the test host needs the Windows Desktop runtime, so it runs only on Windows)
- Format check (what CI enforces): `dotnet format IdlingLightManager.slnx --verify-no-changes --severity warn`
- Auto-fix formatting: `dotnet format IdlingLightManager.slnx`

Tests currently cover only the pure logic in `ActivityFilter`; anything that depends on Windows input still has to be verified by building and running the app on Windows (the tray icon appears; check the ListView log window and `logs/app-*.log`).

## Architecture

- `IdlingLightManager/Program.cs`: entry point. Wires up the Generic Host with the WinForms message loop, registers services in DI (`IdleDetectionService` as a singleton plus an `AddHostedService` forwarding registration, so `MainForm` can call it directly; a second named `HttpClient`, `LightControlTransition`, is registered without the resilience handler), binds and validates options, and logs unhandled thread/domain exceptions. The host runs in the background while `Application.Run(tray)` drives the UI.
- `IdlingLightManager/Services/IdleDetectionService.cs`: `BackgroundService` that runs parallel loops: fast check (turns ON quickly on resume), slow check (idle exceeded, turns OFF), periodic re-assertion (governed by `PeriodicResendMode`: `OnWhileActive` is the default and sends ON while the last input is within the threshold and nothing while idle, and that ON still honors the cooldown rule; `OffWhileIdle` is the previous behavior and sends OFF while the light is believed OFF and idle; `Both` applies both; `None` disables it; it runs only when `PeriodicResendIntervalMinutes` > 0), a retry loop (every send goes through one helper, `SendStateAsync`, which updates `_isLightOn`/`_lightOffAt` only on success and, when `RetryFailedSends` is set, records a single pending send on failure; the retry loop redelivers it every `RetryIntervalSeconds`, drops an automatic pending send that no longer matches the idle state, and the fast/slow/resend loops do not send while a pending send exists; `_pending` is accessed only under `_stateLock`), `SetLightManuallyAsync(state)` (manual ON/OFF from `MainForm`: takes `_stateLock`, updates `_isLightOn`/`_lightOffAt` only on a successful send, a manual OFF starts the cooldown) and `TurnOffForTransitionAsync(reason)` / `NotifyResumedAsync()` for OS power/session transitions (idempotent, take `_stateLock` with a 5 s budget, update state only on a successful OFF; when `RetryFailedSends` is set the single-attempt OFF is repeated every 1 second within the 5 s budget; `StopAsync` calls `base.StopAsync` and then `TurnOffForTransitionAsync("Stopping")`). State transitions are serialized by a `SemaphoreSlim` (`_stateLock`); a cooldown window after turning OFF suppresses spurious ON caused by wireless-device reconnects. `TurnOnAtStartup` gates the startup ON and `LogInputSource` gates the input-source log. Every loop obtains the idle time through one private `GetIdleTime()`; with `IgnoreEmptyMouseInput` set (the default) it asks `InputSourceTracker.GetEffectiveIdleTime` to discount an idle-clock reset that was caused only by an empty mouse report, logs each ignored report once at Debug level, with `IgnoreInjectedInput` set (the default) it also discounts an idle-clock reset caused only by injected input and logs each ignored injected event once at Debug level, and it returns `Win32.GetIdleTime()` unchanged only when both `IgnoreEmptyMouseInput` and `IgnoreInjectedInput` are unset.
- `IdlingLightManager/Services/LightControlService.cs`: posts `{ "state": bool }` to the IoT API. Receives `HttpClient` via `IHttpClientFactory` with a standard resilience handler; `SetLightStateOnceAsync` makes a single attempt through the `LightControlTransition` client (no resilience handler) for transitions. HTTP and URI errors are logged, not rethrown.
- `IdlingLightManager/Services/InputSourceTracker.cs`: hosted service (registered as a singleton plus an `AddHostedService` forwarding registration) that remembers the latest input source for diagnostics. It runs on its own background STA thread (never the UI thread, which can block for up to 5 s on power transitions and would stall system-wide input through the hooks) with a hidden `NativeWindow` that receives Raw Input `WM_INPUT` (`RIDEV_INPUTSINK`, keyboard and mouse) to resolve the device path/type, and low-level keyboard/mouse hooks that only read the injected flag. `Snapshot()` returns the latest device, its type, whether the latest hook event was injected, and the ages of both; `IdleDetectionService` logs it at Information level right after each "activity detected, turning the light ON" message. Hook callbacks and the `WM_INPUT` handler must stay non-blocking and must not log. Setup failures are logged as warnings and never affect the light control. The `WM_INPUT` handler now reads the whole raw packet (`GetRawInputData` with `RID_INPUT` into `Win32.RAWINPUTMOUSE`) and records two ticks, the latest real input (keyboard or non-empty mouse; the start time until one arrives) and the latest empty mouse report (relative mode, no button or wheel flag, zero movement); a packet that cannot be read counts as real input; `GetEffectiveIdleTime(systemIdle, ignoreEmptyMouse, ignoreInjected)` returns `EffectiveIdleResult`. The handler still must not log. The hook callbacks now also record the tick of the latest non-injected hook event (`_lastPhysicalTick`, the start time until one arrives) and of the latest injected one (`_lastInjectedTick`); `_hooksInstalled` is set only when both hooks were installed (the injected filter is disabled otherwise). `GetEffectiveIdleTime` evaluates the two filters independently against the system idle time and returns the larger result, and `EffectiveIdleResult` also carries `IgnoredInjectedTick`; the injected filter never uses the Raw Input ticks because injected input also arrives as `WM_INPUT`.
- `IdlingLightManager/Services/ActivityFilter.cs`: pure static logic with no Windows dependency: `IsEmptyMouseReport` (an absolute-mode event is never empty) and `EffectiveIdle` (returns the system idle time unless the system last-input time is within `AttributionTolerance`, 1 s, of an empty report newer than the latest real input, in which case it returns the time since the latest real input; never smaller than the system idle time) and `EffectiveIdleIgnoringInjected` (applies the same attribution rule as `EffectiveIdle` with the latest non-injected hook tick as the counted event and the latest injected hook tick as the discounted one; both share one private helper).
- `IdlingLightManager/Interop/Win32.cs`: `GetLastInputInfo` P/Invoke; computes idle time with a `uint` cast to survive the 49.7-day `TickCount` wraparound. It also declares the Raw Input and low-level hook APIs used by `InputSourceTracker`.
- `IdlingLightManager/Models/`: options classes (`IdleDetectionOptions`, `LightControlOptions`) bound from configuration. The `IdleDetection` section holds the options (`PeriodicResendMode`, `CooldownSeconds`, `TurnOnAtStartup`, `TurnOffOnSuspend`, `TurnOffOnSessionEnding`, `LogInputSource`, `IgnoreEmptyMouseInput`, `IgnoreInjectedInput`, `RetryFailedSends`, `RetryIntervalSeconds`). `LightControlOptions` and `IdleDetectionOptions` are validated on start (`IdleDetectionOptions`: `RetryIntervalSeconds` >= 1 and `CooldownSeconds` >= 0).
- `IdlingLightManager/UI/`: `TrayApplicationContext` (tray residence, starts the form hidden), `MainForm` (log view and manual control, which goes through `IdleDetectionService.SetLightManuallyAsync` rather than `LightControlService` directly; `WndProc` runs on the UI thread and handles `WM_POWERBROADCAST` suspend/resume-automatic, `WM_QUERYENDSESSION` and `WM_ENDSESSION`, calling `IdleDetectionService` synchronously, gated by `TurnOffOnSuspend` for suspend and `TurnOffOnSessionEnding` for session ending and blocking the UI thread for up to the 5 s budget) and `Sinks/ListViewSink.cs` (Serilog sink that renders into a `ListView`, capped at a fixed row count, marshaling to the UI thread).

## Configuration and secrets

- `IdlingLightManager/appsettings.json` holds defaults and **placeholders** (`YOUR_DEVICE_ID`, `YOUR_API_TOKEN`). Never commit real credentials there.
- `PeriodicResendMode` has no effect while `PeriodicResendIntervalMinutes` is 0 (the default). An existing deployment with the interval > 0 now re-sends ON while active unless `PeriodicResendMode` is set to `OffWhileIdle`.
- `IgnoreEmptyMouseInput` (default `true`) ignores empty mouse reports (zero movement, no buttons) that some receivers emit while idle and the system counts as input; set it to `false` in `appsettings.local.json` to restore the previous behavior.
- `IgnoreInjectedInput` (default `true`) ignores input injected by software (remote-control, macro and keep-awake tools) as activity; physical input still counts; set it to `false` in `appsettings.local.json` to restore the previous behavior.
- Real credentials go in `appsettings.local.json` (git-ignored, loaded as an optional overlay in `Program.cs`). Keep `DeviceId`/`ApiToken`/`ApiBaseUrl` out of version control.
- `LightControl` options are validated on start (`DeviceId` and `ApiToken` must be set), so the app fails fast if credentials are missing.

## Coding conventions

- **StyleCop.Analyzers is enforced** with full documentation rules: every member, including `private` members and fields, requires an XML `///` doc comment. `EnforceCodeStyleInBuild` is on, so style violations surface at build time. Keep doc comments accurate (`param`/`returns` match the signature).
- Line endings are **CRLF** in the editor config (`.gitattributes` uses `text=auto`), 4-space indentation, final newline required (`.editorconfig`).
- Logging uses the `[LoggerMessage]` source generator (`static partial` methods), not string interpolation into loggers.
- Use `ConfigureAwait(false)` on awaits in services.
- Types instantiated only via DI/config binding are `internal sealed` and suppress CA1812 with a justification; keep that pattern rather than removing the analyzer suppression.
- Access the shared idle-state fields (`_isLightOn`, `_lightOffAt`) only while holding `_stateLock`; several helpers document this precondition, so preserve it.
- Intentional behaviors, not bugs: the transition OFF is never cancelled by the host stopping token and is bounded only by the 5 s budget; `LightControlService` swallows `HttpRequestException`/`UriFormatException` after logging.

## Documentation update rules

- Adding or renaming a configuration option: update `appsettings.json`, the matching options class in `Models/`, and this file if it changes user-facing behavior.
- Changing build/publish commands or project layout: update the relevant section above.

## Commits

- Follow [Conventional Commits](https://www.conventionalcommits.org/), with English descriptions. The Release workflow derives the semantic version and changelog from commit types (`feat` is minor, `fix` and most others are patch), so the prefix matters.
