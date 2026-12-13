# Third-Party Notices

This project incorporates third-party software, libraries, source code, and media assets governed by their respective licenses and terms.

---

## Native Libraries and Embedded Source Code

### MinHook
Copyright (C) 2009-2017 Tsuda Kageyu.
All rights reserved.
Used via `MinHook.h` and `minhook-detours` in `src/core/forge/hooks/` and `src/core/forge/Rebound.Forge.Assets/Libs/`.
License: BSD 2-Clause License

```text
Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions
are met:

 1. Redistributions of source code must retain the above copyright
    notice, this list of conditions and the following disclaimer.
 2. Redistributions in binary form must reproduce the above copyright
    notice, this list of conditions and the following disclaimer in the
    documentation and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED
TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A
PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER
OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL,
EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO,
PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR
PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF
LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING
NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### minhook-detours and KNSoft.SlimDetours (https://github.com/KNSoft/SlimDetours, MIT) and Microsoft Detours
- **minhook-detours**: Copyright (c) Michael Maltsev (m417z)
  - Project: https://github.com/m417z/minhook-detours
  - License: MIT License (see full text below)
- **Microsoft Detours**: Copyright (c) Microsoft Corporation
  - Project: https://github.com/microsoft/Detours
  - License: MIT License (see full text below)

### Files Community (Storage and CsWin32 Interop Helpers)
Copyright (c) Files Community
Used in `src/core/Rebound.External.Files/`.
Project: https://github.com/files-community/Files
License: MIT License (see full text below)

### WinUI Gallery (`HomePageHeaderImage`)
Copyright (c) Microsoft Corporation and Contributors (attribution: @RykenApps)
Used in `src/core/Rebound.Core.UI/UserControls/HomePageHeaderImage.xaml` and `HomePageHeaderImage.xaml.cs`.
Project: https://github.com/microsoft/WinUI-Gallery
License: MIT License (see full text below)

---

## NuGet Packages

### Windows App SDK
Packages: `Microsoft.WindowsAppSDK`, `Microsoft.WindowsAppSDK.Foundation`, `Microsoft.WindowsAppSDK.InteractiveExperiences`, `Microsoft.WindowsAppSDK.WinUI`
Copyright (c) Microsoft Corporation. All rights reserved.
License: Microsoft Software License Terms for the Windows App SDK
License URL: https://www.nuget.org/packages/Microsoft.WindowsAppSDK/2.6.5/license (source: https://github.com/microsoft/WindowsAppSDK)

### CommunityToolkit (.NET and Windows Community Toolkit)
Packages: `CommunityToolkit.Mvvm`, `CommunityToolkit.WinUI.Animations`, `CommunityToolkit.WinUI.Behaviors`, `CommunityToolkit.WinUI.Controls.Primitives`, `CommunityToolkit.WinUI.Controls.Segmented`, `CommunityToolkit.WinUI.Controls.SettingsControls`, `CommunityToolkit.WinUI.Controls.Sizers`, `CommunityToolkit.WinUI.Converters`, `CommunityToolkit.WinUI.Extensions`, `CommunityToolkit.WinUI.Helpers`, `CommunityToolkit.WinUI.Media`, `CommunityToolkit.WinUI.Triggers`, `CommunityToolkit.Labs.WinUI.Controls.DataTable`, `CommunityToolkit.Labs.WinUI.DependencyPropertyGenerator`
Copyright (c) .NET Foundation and Contributors
Project: https://github.com/CommunityToolkit
License: MIT License (see full text below)

### Microsoft.Windows.CsWin32
Copyright (c) Microsoft Corporation
Project: https://github.com/microsoft/CsWin32
License: MIT License (see full text below)

### Microsoft.Graphics.Win2D
Copyright (c) Microsoft Corporation
Project: https://github.com/microsoft/Win2D
License: MIT License (see full text below)

### System.Diagnostics.PerformanceCounter
Copyright (c) .NET Foundation and Contributors
Project: https://github.com/dotnet/runtime
License: MIT License (see full text below)

### TerraFX.Interop.Windows
Copyright (c) Tanner Gooding and Contributors
Project: https://github.com/terrafx/terrafx.interop.windows
License: MIT License (see full text below)

### WinUIEx
Copyright (c) 2021-2026 Morten Nielsen
Project: https://github.com/dotMorten/WinUIEx
License: MIT License (see full text below)

### DesktopFlyouts.WinUI
Copyright (c) 0x5BFA
Project: https://github.com/0x5bfa/DesktopFlyouts
License: MIT License (see full text below)

### LiveChartsCore.SkiaSharpView.WinUI (LiveCharts2)
Copyright (c) 2021 Alberto Rodriguez Orozco and LiveCharts Contributors
Project: https://github.com/Live-Charts/LiveCharts2
License: MIT License (see full text below)

- **SkiaSharp & SkiaSharp.Views.WinUI / SkiaSharp.HarfBuzz** (transitive native `libSkiaSharp.dll` and `libHarfBuzzSharp.dll` via `LiveChartsCore.SkiaSharpView.WinUI`)
  - Source: https://github.com/mono/SkiaSharp
  - License: MIT License (SkiaSharp), BSD 3-Clause License (Google Skia, https://skia.org/), Old MIT License (HarfBuzz, https://github.com/harfbuzz/harfbuzz)

### OwlCore.Storage
Copyright (c) Arlo Godfrey and Contributors
Project: https://github.com/Arlodotexe/OwlCore.Storage
License: MIT License (see full text below)

### Dongle.GuidRVAGen
Copyright (c) Dongle
Project: https://github.com/dongle-the-gadget/GuidRVAGen
License: MIT License (see full text below)

---

## Media, Icons, and Trademarks

### Wintoys Icon
Copyright (c) Bogdan Pătrăucean
Used with permission.
Application: https://apps.microsoft.com/detail/9p8ltpgcbzxd

### Windows System Assets
Copyright (c) Microsoft Corporation. All rights reserved.
Microsoft® and Windows™ are registered trademarks of Microsoft Corporation. These assets are used for referential purposes only and remain the intellectual property of Microsoft Corporation. No claim of ownership is made over any Microsoft assets included in this project.

### Display Color Calibration Reference Photographs
- Brightness calibration images (`src/apps/Rebound.ControlPanel/Assets/Photos/Brightness/ColorCalibration_Brightness_Mikhail_Nilov_*.png`): Photography by Mikhail Nilov via Pexels (https://www.pexels.com/license/).
- Contrast calibration images (`src/apps/Rebound.ControlPanel/Assets/Photos/Contrast/ColorCalibration_Contrast_Vanessa_Garcia_*.png`): Photography by Vanessa Garcia via Pexels (https://www.pexels.com/license/).

### Third-Party Application Icons and Banners
Icons and banners representing partner applications in Rebound Hub (`src/system/Rebound.Hub/Assets/AppIcons/PartnerApps/` and `src/system/Rebound.Hub/Assets/AppBanners/`) and web browser icons in Rebound Cleanup (`src/apps/Rebound.Cleanup/Assets/CleanupItems/Browsers/`) remain the property and trademarks of their respective owners and are used for identification and referential purposes only.

---

## Full License Texts

### MIT License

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
