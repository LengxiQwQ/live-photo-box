# Third-Party Software Notices and Licenses

Live Photo Box is licensed under the GNU General Public License v3.0 (GPL-3.0).
This application incorporates or links against the following third-party open-source components:

## Managed UI & Application Dependencies

| Component | Version | License | Source |
| :--- | :--- | :--- | :--- |
| **Avalonia UI** (`Avalonia`, `Avalonia.Desktop`, `Avalonia.Fonts.Inter`) | 12.2.1 | MIT | https://github.com/AvaloniaUI/Avalonia |
| **SkiaSharp** (via Avalonia Skia backend) | bundled | MIT | https://github.com/mono/SkiaSharp |
| **FluentAvaloniaUI** | 3.1.0 | MIT | https://github.com/amwx/FluentAvalonia |
| **FluentIcons.Avalonia / FluentIcons.Avalonia.Fluent** | 2.1.345 | MIT | https://github.com/davidxuang/FluentIcons |
| **CommunityToolkit.Mvvm** | 8.4.2 | MIT | https://github.com/CommunityToolkit/dotnet |
| **Markdig** | 1.3.2 | BSD-2-Clause | https://github.com/xoofx/markdig |
| **PhotoSauce.MagicScaler** | 0.15.0 | MIT | https://github.com/saucecontrol/PhotoSauce |
| **PhotoSauce.NativeCodecs.Libheif** | 1.19.5-preview1 | LGPL-3.0-or-later | https://github.com/saucecontrol/PhotoSauce |
| **System.CommandLine** | 2.0.11 | MIT | https://github.com/dotnet/command-line-api |
| **System.Management** | 8.0.0 | MIT | https://github.com/dotnet/runtime |
| **.NET 10 Runtime** | 10.0.x | MIT | https://github.com/dotnet/runtime |

## Interface Fonts

| Font | License | Source |
| :--- | :--- | :--- |
| **Inter**, supplied by `Avalonia.Fonts.Inter` | SIL Open Font License 1.1 | https://github.com/rsms/inter/tree/0a5106e0b |
| **LPB Noto Sans SC**, derived from Noto Sans SC | SIL Open Font License 1.1 | https://github.com/google/fonts/tree/2894aab31764f10f29c421bdfd2340d3b382d384/ofl/notosanssc |

The Noto Sans SC files cover GB2312, common punctuation, and characters used by the interface translations. The three static weights (400, 600, and 700) are derived from the pinned variable font. The GUI ships both license texts in `licenses/fonts/`.

## Native Media & Codec Dependencies

| Component | License | Notice / Source |
| :--- | :--- | :--- |
| **FFmpeg / libav*** (minimal build inside `LivePhotoBox.Video.Libav.dll`) | GPL-3.0 | Full license text shipped at `licenses/LivePhotoBox.Video.Libav/FFmpeg-COPYING.GPLv3` — https://ffmpeg.org/ |
| **x264** | GPL-2.0-or-later | Copyright notice shipped at `licenses/LivePhotoBox.Video.Libav/x264-copyright.txt` — https://www.videolan.org/developers/x264.html |
| **x265** | GPL-2.0-or-later | Copyright notice shipped at `licenses/LivePhotoBox.Video.Libav/x265-copyright.txt` — https://bitbucket.org/multicoreware/x265_git |
| **libheif** | LGPL-3.0-or-later | https://github.com/strukturag/libheif |
| **libde265** | LGPL-3.0-or-later | https://github.com/strukturag/libde265 |
| **libjpeg-turbo** | IJG / Modified BSD-3-Clause / Zlib | https://github.com/libjpeg-turbo/libjpeg-turbo |

## MIT License (Summary for MIT-licensed dependencies)

Permission is hereby granted, free of charge, to any person obtaining a copy of the above MIT-licensed
software and associated documentation files, to deal in the Software without restriction, including
without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, subject to preserving the respective copyright and permission notices.
THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND.
