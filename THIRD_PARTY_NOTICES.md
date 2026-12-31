# Third-Party Notices

EW Archive Manager is independently developed and is not affiliated with,
sponsored by, or endorsed by EastWest Sounds (EastWest Studios / EWQL).
EastWest and HOOPUS are trademarks of their respective owners; library names
are referenced only for compatibility. No EastWest sample content is included
or redistributed by this project.

## .NET runtime (self-contained builds)

Self-contained `EWArchiveManager.exe` builds bundle the .NET runtime and
Windows Desktop (Windows Forms) framework.

- Project: https://github.com/dotnet/runtime
- Copyright (c) .NET Foundation and Contributors
- License: MIT

```
MIT License

Copyright (c) .NET Foundation and Contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## External tools (not redistributed)

- **robocopy** - Windows built-in command-line utility, invoked locally by the
  application; not bundled with this project.
- **PowerShell 7** - required to run the legacy `EWArchiveManager.ps1` script;
  not bundled with this project. https://github.com/PowerShell/PowerShell
  (MIT, Copyright (c) Microsoft Corporation).
