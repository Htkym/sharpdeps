# Third-party notices

SharpDeps ships one .NET tool for CLI and MCP use. The VSIX includes the same
tool. Its `SharpDeps.Cli.deps.json` lists the managed dependencies. The webview
layout engine is specific to the VSIX.

## elkjs (layout engine)

- Package: `elkjs`
- Licence: Eclipse Public License 2.0 (EPL-2.0)
- How it ships: bundled into `media/workers/elkLayout.worker.js`, which the webview runs
  in a worker to lay out the graph.
- Source: https://github.com/kieler/elkjs
- Full licence text: [resources/ELK-LICENSE.md](resources/ELK-LICENSE.md).

## Roslyn and .NET libraries

SharpDeps uses the local .NET SDK for Roslyn, MSBuild and their workspace
dependencies. The tool includes MSBuildLocator and selected .NET libraries.
The x64 packages can also include a .NET Native AOT launcher and the .NET
hosting library. Their MIT licence and third-party notices are included
in `licenses/dotnet/` in those packages.

## SQLite

The index uses Microsoft.Data.Sqlite (MIT) and SQLitePCLRaw (Apache-2.0,
copyright 2014-2024 SourceGear, LLC), including native `e_sqlite3` builds.
SQLite itself is in the public domain.

Full Apache licence text: [resources/APACHE-2.0-LICENSE.txt](resources/APACHE-2.0-LICENSE.txt).

The upstream package metadata records the licences and sources:
https://github.com/dotnet/dotnet and https://github.com/ericsink/SQLitePCL.raw.
SQLite's public-domain dedication is available at https://sqlite.org/copyright.html.

## NuGet package inspection

SharpDeps uses NuGet.Packaging and NuGet.Frameworks (Apache-2.0) to inspect
packages. See the [NuGet source and licence](https://github.com/NuGet/NuGet.Client).

## Syntamark

The CLI, MCP server and VSIX use [Syntamark 4.0.1](https://www.nuget.org/packages/Syntamark/4.0.1)
for Markdown parsing. The [runtime pin](https://github.com/Htkym/sharpdeps/blob/main/docs/contracts/markdown-runtime-pin.json)
identifies the package and the .NET 11 assembly. The following notices cover the
[parser](https://github.com/Htkym/syntamark/tree/e7146561a5e7bbcbb110e6bef3cd26b910257728)
and the WHATWG character references and Unicode case-folding data it includes.

### Syntamark licence

```text
MIT License

Copyright (c) 2026 Htkym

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

### WHATWG character references

```text
HTML named character reference data
https://html.spec.whatwg.org/entities.json

Copyright WHATWG (Apple, Google, Mozilla, Microsoft).

The HTML Standard licenses portions incorporated into source code under the
BSD 3-Clause License. See:
https://html.spec.whatwg.org/multipage/acknowledgements.html#ipr

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its contributors
   may be used to endorse or promote products derived from this software
   without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### Unicode case folding

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 1991-2026 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.
```
