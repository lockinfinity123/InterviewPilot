# My build fails with a compiler or restore error

Keywords: build error, compile error, restore, nuget, sdk, target framework

Copy the first compiler error, not just the last line, and confirm the SDK and package versions. Run a clean restore and rebuild. Check for mismatched target frameworks or a stale lock file. If the error persists, share the minimal project and the build log with a human engineer.
