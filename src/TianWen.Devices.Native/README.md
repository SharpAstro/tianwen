# SharpAstro.TianWen.Devices.Native

Native vendor drivers for [SharpAstro.TianWen](https://www.nuget.org/packages/SharpAstro.TianWen): cameras, focusers and
filter wheels from ZWO, QHYCCD, Player One, ToupTek (with the brands built on its SDK) and SVBONY, each through the
vendor's own SDK.

It is a package of its own so that an app which only reads or processes images does not ship the vendors' driver
binaries. An app that connects hardware references this package as well as SharpAstro.TianWen.

## Install

```bash
dotnet add package SharpAstro.TianWen.Devices.Native
```

## Use

Register the vendors you want as device sources, beside the rest of your TianWen services:

```csharp
using TianWen.Lib.Extensions;

services
    .AddZWO()
    .AddQHY()
    .AddPlayerOne()
    .AddToupTek()
    .AddSVBony();
```

Each call adds that vendor's device source, so its devices show up in discovery with the other sources TianWen
offers (ASCOM, Alpaca, mounts on a serial port and so on). Leave out a vendor and its SDK is never loaded.

## What it drives

| Call | Vendor SDK package | Devices |
| --- | --- | --- |
| `AddZWO()` | [SharpAstro.ZWOptical.SDK](https://www.nuget.org/packages/SharpAstro.ZWOptical.SDK) | ASI cameras, EAF focusers, EFW filter wheels |
| `AddQHY()` | [SharpAstro.QHYCCD.SDK](https://www.nuget.org/packages/SharpAstro.QHYCCD.SDK) | QHY cameras and filter wheels, QFOC focusers |
| `AddPlayerOne()` | [SharpAstro.PlayerOne.SDK](https://www.nuget.org/packages/SharpAstro.PlayerOne.SDK) | Player One cameras; the one vendor here with macOS drivers |
| `AddToupTek()` | [SharpAstro.ToupTek.SDK](https://www.nuget.org/packages/SharpAstro.ToupTek.SDK) | ToupTek cameras and the brands on its SDK (Altair, Omegon, OGMA and others) |
| `AddSVBony()` | [SharpAstro.SVBony.SDK](https://www.nuget.org/packages/SharpAstro.SVBony.SDK) | SVBONY cameras on SVBCameraSDK (SV305 to SV905C, SV605CC, SC432M) |

All five implement [SharpAstro.TianWen.DAL](https://www.nuget.org/packages/SharpAstro.TianWen.DAL), the common
contract over the vendors' native camera SDKs.

## Notes

- The namespaces are TianWen.Lib's (`TianWen.Lib.Devices.ZWO`, `TianWen.Lib.Extensions` and so on): this package is a
  deployment split of the library, not a separate API.
- Up to 10.1 it was published as `TianWen.Devices.Native`, now deprecated in favour of this id.
- Licence: AGPL-3.0-or-later with the additional permission in `LICENSE.EXCEPTION`, which is what allows this code to
  link the vendors' proprietary SDKs. Both files are in the package.

Source, issues and the apps built on it: [github.com/SharpAstro/tianwen](https://github.com/SharpAstro/tianwen).
