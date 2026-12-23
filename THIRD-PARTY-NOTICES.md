# Third-party notices

SilkSync includes or builds on the following. Thank you to their authors.

## Steam Achievement Manager — `SAM.API.dll` (included in the Windows PC app)

https://github.com/gibbed/SteamAchievementManager

```
zlib License

Copyright (c) 2024 Rick (rick 'at' gibbed 'dot' us)

This software is provided 'as-is', without any express or implied
warranty. In no event will the authors be held liable for any damages
arising from the use of this software.

Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:

1. The origin of this software must not be misrepresented; you must not
   claim that you wrote the original software. If you use this software
   in a product, an acknowledgment in the product documentation would
   be appreciated but is not required.

2. Altered source versions must be plainly marked as such, and must not
   be misrepresented as being the original software.

3. This notice may not be removed or altered from any source
   distribution.
```

`SAM.API.dll` is included unmodified, from Steam Achievement Manager 7.0.41.

## Fonts — SIL Open Font License 1.1

Used for the logo and the app text (rendered into the Switch app, embedded in the PC app).
The full license texts are in `assets/fonts/`.

- **Cinzel** — Copyright 2020 The Cinzel Project Authors (https://github.com/NDISCOVER/Cinzel)
- **EB Garamond** — Copyright 2017 The EB Garamond Project Authors (https://github.com/octaviopardo/EBGaramond12)
- **Noto Sans** — Copyright 2022 The Noto Project Authors (https://github.com/notofonts/latin-greek-cyrillic)

## Linux PC app

The Linux `SilkSync` binary is self-contained and includes these libraries:

- **.NET runtime**: MIT License, Copyright (c) .NET Foundation and Contributors (https://github.com/dotnet/runtime)
- **Avalonia**: MIT License, Copyright 2013-2025 The AvaloniaUI Project (https://github.com/AvaloniaUI/Avalonia)
- **SkiaSharp and HarfBuzzSharp**: MIT License, Copyright (c) 2015-2016 Xamarin, Inc., Copyright (c) 2017-2018 Microsoft Corporation (https://github.com/mono/SkiaSharp)
- **Skia**: BSD 3-Clause License, Copyright Google Inc. (https://skia.org)
- **HarfBuzz**: MIT-style license, Copyright Behdad Esfahbod, Google, Red Hat and others (https://github.com/harfbuzz/harfbuzz)

The full notices for Skia, HarfBuzz and their dependencies ship in the SkiaSharp and HarfBuzzSharp NuGet packages (`THIRD-PARTY-NOTICES.txt`).

It ships no Steam library. Achievements use the `libsteam_api.so` that comes with the game.

## libnx / devkitPro (Switch app)

The Switch app is built with devkitPro's devkitA64 and libnx (ISC License).
https://github.com/switchbrew/libnx

## Area names

The respawn-scene → region table in `art/areas.txt` was compiled by hand, using the zone list of
[silkedit](https://github.com/akhoury6/silkedit) as a reference for which scenes belong to which region.
No code or files from silkedit are included.
