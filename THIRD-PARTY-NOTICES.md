# Third-Party Notices

CrabCommander is licensed under the GNU Affero General Public License v3.0 or later (`AGPL-3.0-or-later`); see [COPYING.md](COPYING.md) for the full license text.

This document lists the third-party software, fonts, icons, native libraries, .NET runtime components, and theme palette attributions bundled with CrabCommander source and/or self-contained release distributions (`UI.Desktop`, `Server.Grpc`, and `Decoder.Worker`). Debug-only and test-only dependencies (such as `AvaloniaUI.DiagnosticsSupport`, `xUnit`, `Microsoft.NET.Test.Sdk`, and `coverlet.collector`) are excluded from release distributions.

---

## 1. Bundled Fonts & Icons

| Component | Version | Repository / Files | Copyright / Author | License | Source |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Fira Code** | 6.002 | `UI/Assets/Fonts/FiraCode-Regular.ttf` | Copyright 2014–2021 The Fira Code Project Authors (Carrois Corporate, Edenspiekermann AG, Nikita Prokopov) | `OFL-1.1` | https://github.com/tonsky/FiraCode |
| **Nunito** | 3.602 | `UI/Assets/Fonts/Nunito-*.ttf` (14 weights/styles) | Copyright 2014 The Nunito Project Authors | `OFL-1.1` | https://github.com/googlefonts/nunito |
| **Font Awesome 6 Free Solid** | 6.5.1 | `UI/Assets/Fonts/fa-solid-900.ttf` | Copyright (c) Font Awesome | `OFL-1.1` (font files) / `CC-BY-4.0` (icons) | https://fontawesome.com |
| **Inter** | 12.1.3 (package) | Bundled via `Avalonia.Fonts.Inter` | Copyright 2020 The Inter Project Authors | `OFL-1.1` | https://github.com/rsms/inter |
| **Google Material Symbols** | — | `UI/Assets/Icons/cycle_24dp_E3E3E3_FILL0_wght400_GRAD0_opsz24.png` | Copyright Google LLC | `Apache-2.0` | https://github.com/google/material-design-icons |

---

## 2. Bundled Native Libraries & Runtimes

### .NET 10 Runtime & ASP.NET Core Runtime
- **Bundled in:** Self-contained portable client (`CrabCommander`, `Decoder.Worker`, `Server.Grpc`) and remote Linux server bundles.
- **Copyright:** © Microsoft Corporation and .NET Foundation contributors
- **License:** `MIT`
- **Source:** https://github.com/dotnet/runtime and https://github.com/dotnet/aspnetcore

### FFmpeg 9.0.3 & Statically Linked Decoder Libraries
- **Packages:** `CrabCommander.FFmpeg.Native.{linux-x64, linux-arm64, osx-arm64, win-x64, win-arm64}` `9.0.3`
- **License:** `LGPL-2.1-or-later` (FFmpeg `LGPL-2.1-or-later`, dav1d `BSD-2-Clause`, zlib `Zlib`; compatible with CrabCommander's `AGPL-3.0-or-later`)
- **Upstream Sources:** https://ffmpeg.org, https://code.videolan.org/videolan/dav1d, https://zlib.net, and https://github.com/anyoun/CrabCommander-FFmpeg
- **Complete Corresponding Source:** https://github.com/anyoun/CrabCommander-FFmpeg/releases/tag/v9.0.3 (official PGP-verified `ffmpeg-9.0.3.tar.xz` + `.asc`, `dav1d-1.6.0.tar.xz`, `zlib-1.4.tar.xz`, and build scripts)

Included shared libraries across target platforms:
- **Core FFmpeg libraries:** decoder-only `libavutil` (61), `libavcodec` (63), `libavformat` (63), `libswresample` (7), and `libswscale` (10) with statically linked `dav1d` 1.6.0 and `zlib` 1.4 — zero GPL, zero encoders, zero muxers, zero filters, zero devices, zero network protocols, zero CLI tools, and zero MSBuild `.targets`.
- **Full component notices:** Each runtime package bundles `FFmpeg-THIRD-PARTY-NOTICES.txt` with exact upstream URLs, SHA-256 checksums, PGP fingerprint, configure flags, and license notices.

### PDFium
- **Packages:** `bblanchon.PDFium.Linux`, `bblanchon.PDFium.macOS`, `bblanchon.PDFium.Win32` (`160.0.8193`)
- **Copyright:** PDFium: Copyright 2014 The PDFium Authors; NuGet packaging: Copyright © Benoît Blanchon 2017–2025
- **License:** PDFium: `BSD-3-Clause`; NuGet packaging: `Apache-2.0`
- **Source:** https://pdfium.googlesource.com/pdfium and https://github.com/bblanchon/pdfium-binaries

### Skia & SkiaSharp
- **Packages:** `SkiaSharp`, `SkiaSharp.NativeAssets.Linux`, `SkiaSharp.NativeAssets.macOS`, `SkiaSharp.NativeAssets.Win32` (`3.119.4`)
- **Copyright:** Skia: Copyright (c) 2011 Google Inc.; SkiaSharp: Copyright (c) 2015–2016 Xamarin, Inc. / Copyright (c) 2017–2018 Microsoft Corporation
- **License:** Skia: `BSD-3-Clause`; SkiaSharp: `MIT`
- **Source:** https://skia.org and https://github.com/mono/SkiaSharp

### HarfBuzz & HarfBuzzSharp
- **Packages:** `HarfBuzzSharp`, `HarfBuzzSharp.NativeAssets.Linux`, `HarfBuzzSharp.NativeAssets.macOS`, `HarfBuzzSharp.NativeAssets.Win32` (`8.3.1.3`)
- **Copyright:** HarfBuzz: Copyright © The HarfBuzz Project; HarfBuzzSharp: © Microsoft Corporation
- **License:** HarfBuzz: `MIT` (Old MIT); HarfBuzzSharp: `MIT`
- **Source:** https://github.com/harfbuzz/harfbuzz and https://github.com/mono/SkiaSharp

### ANGLE (Windows Desktop Builds)
- **Package:** `Avalonia.Angle.Windows.Natives` (`2.1.27548.20260419`)
- **Copyright:** Copyright 2018 The ANGLE Project Authors
- **License:** `BSD-3-Clause` (see the ANGLE-specific non-endorsement notice in the appendix below)
- **Source:** https://chromium.googlesource.com/angle/angle

### SQLite & SQLitePCLRaw
- **Packages:** `SQLitePCLRaw.bundle_e_sqlite3`, `SQLitePCLRaw.core`, `SQLitePCLRaw.lib.e_sqlite3`, `SQLitePCLRaw.provider.e_sqlite3` (`2.1.12`)
- **Copyright:** SQLite: Public Domain; SQLitePCLRaw: Copyright 2014–2024 SourceGear, LLC
- **License:** SQLite: Public Domain; SQLitePCLRaw: `Apache-2.0`
- **Source:** https://www.sqlite.org and https://github.com/ericsink/SQLitePCL.raw

---

## 3. Bundled .NET / Managed Libraries

The following runtime NuGet packages are bundled in `UI.Desktop`, `Server.Grpc`, and/or `Decoder.Worker`:

| Component / Package(s) | Version | Copyright / Author | License | Source |
| :--- | :--- | :--- | :--- | :--- |
| **Avalonia UI** (`Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent`, `Avalonia.Fonts.Inter`, `Avalonia.Skia`, `Avalonia.HarfBuzz`, `Avalonia.Win32`, `Avalonia.Native`, `Avalonia.X11`, `Avalonia.FreeDesktop`, `Avalonia.FreeDesktop.AtSpi`, `Avalonia.Remote.Protocol`) | 12.1.3 | Copyright 2013–2026 © The AvaloniaUI Project | `MIT` | https://avaloniaui.net/ |
| **Avalonia.ReactiveUI** | 11.3.8 | Copyright 2013–2025 © The AvaloniaUI Project | `MIT` | https://avaloniaui.net/ |
| **Avalonia.BuildServices** | 11.3.2 | Copyright 2023–2025 © The AvaloniaUI Project | `MIT` | https://avaloniaui.net/ |
| **Avalonia.Xaml.Behaviors** (`Avalonia.Xaml.Behaviors`, `Avalonia.Xaml.Interactivity`, `Avalonia.Xaml.Interactions*`) | 11.3.0.6 | Copyright © Wiesław Šoltés 2025 | `MIT` | https://github.com/wieslawsoltes/Xaml.Behaviors |
| **BouncyCastle.Cryptography** | 2.7.0 | Copyright © Legion of the Bouncy Castle Inc. 2000–2026 | `MIT` | https://www.bouncycastle.org/ |
| **DynamicData** | 8.4.1 | Copyright (c) Roland Pheasant 2011–2024 | `MIT` | https://github.com/reactivemarbles/DynamicData |
| **Everything3.Net** (in-repo MIT library; integrated via `Common`) | 1.0 | Copyright (C) 2023-2026 David Carpenter (voidtools); Copyright (C) 2026 CrabCommander Contributors | `MIT` | https://github.com/voidtools/everything_sdk3 |
| **FFmpeg.AutoGen** (`FFmpeg.AutoGen.Abstractions`, `FFmpeg.AutoGen.Bindings.DynamicallyLoaded`) | 9.0.1.1 | Copyright © Ruslan Balanukhin 2025 | `MIT` | https://github.com/Ruslan-B/FFmpeg.AutoGen |
| **FuzzySharp** | 2.0.2 | Jacob Bayer | `MIT` | https://github.com/JakeBayer/FuzzySharp |
| **Google.Protobuf** | 3.34.1 | Copyright 2015, Google Inc. | `BSD-3-Clause` | https://github.com/protocolbuffers/protobuf |
| **gRPC for .NET** (`Grpc.AspNetCore.Server`, `Grpc.Net.Client`, `Grpc.Net.Common`, `Grpc.Core.Api`) | 2.76.0 | Copyright 2019 The gRPC Authors | `Apache-2.0` | https://github.com/grpc/grpc-dotnet |
| **HanumanInstitute.MvvmDialogs** (`HanumanInstitute.MvvmDialogs`, `HanumanInstitute.MvvmDialogs.Avalonia`) | 2.3.0 | Copyright © 2009–2026 MVVM Dialogs contributors | `MIT` | https://github.com/mysteryx93/HanumanInstitute.MvvmDialogs |
| **MicroCom.Runtime** | 0.11.6 | Copyright 2021 © Nikita Tsukanov | `MIT` | https://github.com/kekekeks/MicroCom |
| **Microsoft Entity Framework Core & SQLite Provider** (`Microsoft.EntityFrameworkCore`, `Abstractions`, `Analyzers`, `Relational`, `Sqlite`, `Sqlite.Core`, `Microsoft.Data.Sqlite.Core`) | 10.0.12 | © Microsoft Corporation | `MIT` | https://github.com/dotnet/efcore |
| **Microsoft.Extensions.\*** (`Caching.Abstractions`, `Caching.Memory`, `Configuration.Abstractions`, `DependencyInjection`, `DependencyInjection.Abstractions`, `DependencyModel`, `Logging`, `Logging.Abstractions`, `Options`, `Primitives`) | 10.0.12 | © Microsoft Corporation | `MIT` | https://github.com/dotnet/runtime |
| **ReactiveUI** | 20.1.1 | Copyright (c) .NET Foundation and Contributors | `MIT` | https://reactiveui.net/ |
| **SharpYaml** | 2.1.5 | Alexandre Mutel | `MIT` | https://github.com/xoofx/SharpYaml |
| **Splat** | 15.1.1 | Copyright (c) .NET Foundation and Contributors | `MIT` | https://github.com/reactiveui/splat |
| **SSH.NET** | 2026.0.0 | Copyright © Renci 2010–2026 | `MIT` | https://github.com/sshnet/SSH.NET |
| **System.ComponentModel.Annotations** | 5.0.0 | © Microsoft Corporation | `MIT` | https://github.com/dotnet/runtime |
| **System.Reactive** | 6.1.0 | Copyright (c) .NET Foundation and Contributors | `MIT` | https://github.com/dotnet/reactive |
| **Tmds.DBus.Protocol** | 0.94.1 | Tom Deseyn | `MIT` | https://github.com/tmds/Tmds.DBus |
| **ZstdSharp.Port** | 0.9.1 | Copyright Oleg Stepanischev 2026 (managed port of Zstandard, Copyright Meta Platforms, Inc., `BSD-3-Clause`) | `MIT` | https://github.com/oleg-st/ZstdSharp |

---

## 4. Theme Color Palette Credits

Several shipped YAML theme files in `themes/` adapt color palettes from the following open-source color schemes:

- **Catppuccin Mocha** (`themes/catppuccin-mocha.yaml`) — `MIT` — https://github.com/catppuccin/catppuccin
- **Gruvbox** (`themes/gruvbox-dark.yaml`) — `MIT` — https://github.com/morhetz/gruvbox
- **Nord** (`themes/nord.yaml`) — `MIT` — https://github.com/nordtheme/nord
- **Solarized** (`themes/solarized.yaml`, `themes/solarized-light.yaml`) — `MIT` — https://ethanschoonover.com/solarized/

---

## 5. License Texts & Canonical References

### SIL Open Font License, Version 1.1 (`OFL-1.1`)

```text
SIL OPEN FONT LICENSE Version 1.1 - 26 February 2007

PREAMBLE
The goals of the Open Font License (OFL) are to stimulate worldwide
development of collaborative font projects, to support the font creation
efforts of academic and linguistic communities, and to provide a free and
open framework in which fonts may be shared and improved in partnership
with others.

The OFL allows the licensed fonts to be used, studied, modified and
redistributed freely as long as they are not sold by themselves. The
fonts, including any derivative works, can be bundled, embedded,
redistributed and/or sold with any software provided that any reserved
names are not used by derivative works. The fonts and derivatives,
however, cannot be released under any other type of license. The
requirement for fonts to remain under this license does not apply
to any document created using the fonts or their derivatives.

DEFINITIONS
"Font Software" refers to the set of files released by the Copyright
Holder(s) under this license and clearly marked as such. This may
include source files, build scripts and documentation.

"Reserved Font Name" refers to any names specified as such after the
copyright statement(s).

"Original Version" refers to the collection of Font Software components as
distributed by the Copyright Holder(s).

"Modified Version" refers to any derivative made by adding to, deleting,
or substituting -- in part or in whole -- any of the components of the
Original Version, by changing formats or by porting the Font Software to a
new environment.

"Author" refers to any designer, engineer, programmer, technical
writer or other person who contributed to the Font Software.

PERMISSION & CONDITIONS
Permission is hereby granted, free of charge, to any person obtaining
a copy of the Font Software, to use, study, copy, merge, embed, modify,
redistribute, and sell modified and unmodified copies of the Font
Software, subject to the following conditions:

1) Neither the Font Software nor any of its individual components,
in Original or Modified Versions, may be sold by itself.

2) Original or Modified Versions of the Font Software may be bundled,
redistributed and/or sold with any software, provided that each copy
contains the above copyright notice and this license. These can be
included either as stand-alone text files, human-readable headers or
in the appropriate machine-readable metadata fields within text or
binary files as long as those fields can be easily viewed by the user.

3) No Modified Version of the Font Software may use the Reserved Font
Name(s) unless explicit written permission is granted by the corresponding
Copyright Holder. This restriction only applies to the primary font name as
presented to the users.

4) The name(s) of the Copyright Holder(s) or the Author(s) of the Font
Software shall not be used to endorse or promote products derived from
this Font Software without specific prior written permission.

5) The Font Software, modified or unmodified, in part or in whole,
must be distributed entirely under this license, and must not be
distributed under any other license. The requirement for fonts to
remain under this license does not apply to any document created
using the Font Software.

TERMINATION
This license becomes null and void if any of the above conditions are
not met.

DISCLAIMER
THE FONT SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO ANY WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT
OF COPYRIGHT, PATENT, TRADEMARK, OR OTHER RIGHT. IN NO EVENT SHALL THE
COPYRIGHT HOLDER BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
INCLUDING ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR
CONSEQUENTIAL DAMAGES, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE FONT SOFTWARE
OR THE USE OR OTHER DEALINGS IN THE FONT SOFTWARE.
```

### MIT License (`MIT`)

```text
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

### BSD 3-Clause License (`BSD-3-Clause`)

```text
Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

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

**ANGLE-specific non-endorsement clause** (`Avalonia.Angle.Windows.Natives`, Copyright 2018 The ANGLE Project Authors):

```text
    Neither the name of TransGaming Inc., Google Inc., 3DLabs Inc.
    Ltd., nor the names of their contributors may be used to endorse
    or promote products derived from this software without specific
    prior written permission.
```

### BSD 2-Clause License (`BSD-2-Clause`)

```text
Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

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

### Canonical License URLs

- **Apache License, Version 2.0 (`Apache-2.0`):** https://www.apache.org/licenses/LICENSE-2.0
- **GNU General Public License / Lesser General Public License (`GPL`, `LGPL`):** https://www.gnu.org/licenses/
- **Creative Commons Attribution 4.0 International (`CC-BY-4.0`):** https://creativecommons.org/licenses/by/4.0/
