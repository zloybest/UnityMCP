# Changelog

All notable changes to UnityMCP are documented here.

## [Unreleased]

### Fixed

- Reject `run_tests` and `run_tests_filtered` with `compilation_failed` when Unity
  would run stale assemblies after a failed script compilation. Expose
  `scriptCompilationFailed` in `get_editor_state`.
- Fix `get_console` severity and `logTypes` filtering for Unity 6. Ordinary logs,
  warnings, and errors now retain their severity even when messages mention
  exceptions or Unity adds stack trace flags.
- Restore Unity 6.6 compilation by tracking prefab roots directly during unpacking.
  This removes the call to the obsolete `GetInstanceID()` API.

## [0.23.0] - 2026-08-10

### Added

- Integrated the former KebabProxy as the zero-dependency `Proxy~` Node.js tool.
- Added reload-tolerant stdio forwarding, optional HTTP forwarding, authentication token
  support, privacy-conscious logging defaults, and Node integration tests.
- Documented direct Streamable HTTP and proxy-based client configurations, including
  migration from the former KebabMCP/KebabProxy names.

## [0.22.3] - 2026-08-10

### Fixed

- Added the Newtonsoft JSON precompiled reference to the package test assembly.

## [0.22.2] - 2026-08-10

### Fixed

- Fully qualified the Package Manager `PackageInfo` type for Unity 6 compatibility.

## [0.22.1] - 2026-08-10

### Fixed

- Removed duplicate Unity Test Runner references from the package test assembly.

## [0.22.0] - 2026-08-10

### Changed

- Renamed KebabMCP to UnityMCP, including assemblies, public editor types, settings,
  logs, resource URIs, authentication header, and performance-test environment key.
- Extracted the package and its tests from kebabpunk into a standalone UPM repository.
- Resolved the Windows reload-safe broker from the installed package directory.

[0.23.0]: https://github.com/zloybest/UnityMCP/releases/tag/v0.23.0
[0.22.3]: https://github.com/zloybest/UnityMCP/releases/tag/v0.22.3
[0.22.2]: https://github.com/zloybest/UnityMCP/releases/tag/v0.22.2
[0.22.1]: https://github.com/zloybest/UnityMCP/releases/tag/v0.22.1
[0.22.0]: https://github.com/zloybest/UnityMCP/releases/tag/v0.22.0
