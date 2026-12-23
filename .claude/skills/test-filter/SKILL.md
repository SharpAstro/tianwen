---
name: test-filter
description: Run TianWen tests matching a name pattern via `dotnet test --filter "FullyQualifiedName~<pattern>"`. Use when the user asks to run specific tests by name (e.g. "run the Mosaic tests", "test the Session class", "run guider tests"). Dispatches between TianWen.Lib.Tests, TianWen.Lib.Tests.Functional and TianWen.Lib.Tests.Gpu based on the pattern.
---

Usage: `/test-filter <pattern>` or pass the pattern as an argument.

Examples: `Mosaic`, `Session`, `Guider|NeuralGuide`, `Catalog`.

Runs from src/ directory:
```
cd src && dotnet test TianWen.Lib.Tests --filter "FullyQualifiedName~<pattern>"
```

For functional tests (Session*, GuiderCalibration*, GuideLoop*), use the
functional test project instead:
```
cd src && dotnet test TianWen.Lib.Tests.Functional --filter "FullyQualifiedName~<pattern>"
```

For tests that drive a real GPU (`Gpu*`, `Vk*`, `*GpuTests`, `StretchUboChangeDetection*`), use the GPU
project, which runs them in a process of its own on one shared Vulkan device:
```
cd src && dotnet test TianWen.Lib.Tests.Gpu --filter "FullyQualifiedName~<pattern>"
```

On a computer that is also in use, give the run a memory limit: build the project first, then run its program
through `tools/run-capped.ps1`, which prints how much the run took and ends it when its time is up:
```
pwsh tools/run-capped.ps1 -LimitMB 1200 src/TianWen.Lib.Tests/bin/Release/net10.0/TianWen.Lib.Tests.exe -class TianWen.Lib.Tests.<Class> -maxThreads 2
```

IMPORTANT: Never run unit and functional tests concurrently - thread pool
starvation causes flakes. Run one project at a time.

Show full output - do not pipe through head or tail. A summary line with no test name
cannot be acted on: you can neither attribute a regression nor recognise a flake.

When the run must leave evidence behind - a full suite, a failure whose name was not
captured, or anything suspected of being intermittent - use `/test-run` instead. It writes
a TRX, keeps the console log, and enables `--hangdump` so a hang is distinguishable from
a slow test.
