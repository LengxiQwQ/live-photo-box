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
