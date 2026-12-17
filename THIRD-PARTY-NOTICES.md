# Third-party notices

Mailgrove includes or links the components below. Each stays under its own license. The license names are SPDX identifiers taken from the package metadata (checked against the NuGet packages that ship in the published app).

## Components

| Component | Version | License | Source |
|---|---|---|---|
| MailKit, MimeKit (Core, Cryptography) | 5.1.1 | MIT | https://github.com/jstedfast/MailKit |
| MsgReader | 6.2.1 | MIT | https://github.com/Sicos1977/MSGReader |
| XstReader.Api | 1.0.6 | MS-PL | https://github.com/iluvadev/XstReader |
| OpenMcdf | 3.4.0 | MPL-2.0 | https://github.com/ironfede/openmcdf |
| UTF.Unknown | 2.8.0 | MPL-1.1 | https://github.com/CharsetDetector/UTF-unknown |
| RtfPipe | 2.0.7677.4303 | MIT (upstream `LICENSE`; the package has no license metadata) | https://github.com/erdomke/RtfPipe |
| PdfPig | 0.1.16 | Apache-2.0 | https://github.com/UglyToad/PdfPig |
| SQLitePCLRaw (core, provider, bundle_e_sqlite3, lib.e_sqlite3) | 2.1.14 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw |
| SQLite (inside e_sqlite3) | | Public domain | https://sqlite.org/copyright.html |
| Microsoft.Data.Sqlite | 10.0.16 | MIT | https://github.com/dotnet/efcore |
| HtmlSanitizer, AngleSharp, AngleSharp.Css | 11.0.88 / 1.11.1 / 1.6.0 | MIT | https://github.com/mganss/HtmlSanitizer |
| BouncyCastle.Cryptography | 2.7.0 | MIT | https://github.com/bcgit/bc-csharp |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | https://github.com/CommunityToolkit/dotnet |
| H.NotifyIcon.WinUI | 2.3.2 | MIT | https://github.com/HavenDV/H.NotifyIcon |
| WinUIEx | 2.10.0 | MIT | https://github.com/dotMorten/WinUIEx |
| Velopack (installer and update library; `Update.exe` and `Setup.exe` are built from it) | 1.2.161 | MIT | https://github.com/velopack/velopack |
| Microsoft.Extensions.DependencyInjection | 8.0.1 | MIT | https://github.com/dotnet/runtime |
| Microsoft.Bcl.Cryptography, System.Security.Cryptography.Pkcs, System.Formats.Asn1 | 10.0.16 | MIT | https://github.com/dotnet/runtime |
| Other `System.*` / `Microsoft.*` support packages (Microsoft.IO.RecyclableMemoryStream, Microsoft.Maui.Graphics, System.Drawing.Common, Microsoft.Win32.Registry and similar) | various | MIT | https://github.com/dotnet |
| Windows App SDK (WinUI 3, Foundation, Base, InteractiveExperiences and related runtime) | 2.7.2 | Microsoft Windows App SDK license (`license.txt` in the package) | https://github.com/microsoft/WindowsAppSDK |
| Microsoft Edge WebView2 SDK | 1.0.3719.77 | Microsoft WebView2 license (`LICENSE.txt` in the package) | https://aka.ms/webview2 |
| .NET runtime (self-contained) | 8.0 | MIT | https://github.com/dotnet/runtime |

The Windows App SDK and the .NET runtime are shipped with the app because it is published self-contained. The WebView2 runtime itself is not shipped; the app uses the one installed on the PC.

## Notices that require attribution or source availability

### MS-PL: XstReader.Api

Copyright (c) 2016, Dijji; 2021, iluvadev. Released under the Microsoft Public License (Ms-PL).

Microsoft Public License (Ms-PL)

This license governs use of the accompanying software. If you use the software, you accept this license. If you do not accept the license, do not use the software.

1. Definitions
The terms "reproduce," "reproduction," "derivative works," and "distribution" have the same meaning here as under U.S. copyright law. A "contribution" is the original software, or any additions or changes to the software. A "contributor" is any person that distributes its contribution under this license. "Licensed patents" are a contributor's patent claims that read directly on its contribution.

2. Grant of Rights
(A) Copyright Grant- Subject to the terms of this license, including the license conditions and limitations in section 3, each contributor grants you a non-exclusive, worldwide, royalty-free copyright license to reproduce its contribution, prepare derivative works of its contribution, and distribute its contribution or any derivative works that you create.
(B) Patent Grant- Subject to the terms of this license, including the license conditions and limitations in section 3, each contributor grants you a non-exclusive, worldwide, royalty-free license under its licensed patents to make, have made, use, sell, offer for sale, import, and/or otherwise dispose of its contribution in the software or derivative works of the contribution in the software.

3. Conditions and Limitations
(A) No Trademark License- This license does not grant you rights to use any contributors' name, logo, or trademarks.
(B) If you bring a patent claim against any contributor over patents that you claim are infringed by the software, your patent license from such contributor to the software ends automatically.
(C) If you distribute any portion of the software, you must retain all copyright, patent, trademark, and attribution notices that are present in the software.
(D) If you distribute any portion of the software in source code form, you may do so only under this license by including a complete copy of this license with your distribution. If you distribute any portion of the software in compiled or object code form, you may only do so under a license that complies with this license.
(E) The software is licensed "as-is." You bear the risk of using it. The contributors give no express warranties, guarantees or conditions. You may have additional consumer rights under your local laws which this license cannot change. To the extent permitted under your local laws, the contributors exclude the implied warranties of merchantability, fitness for a particular purpose and non-infringement.

### MPL-2.0: OpenMcdf, and MPL-1.1: UTF.Unknown

Copyright (c) 2010-2026 Federico Blaseotto, Jeremy Powell (OpenMcdf); copyright of the UTF-unknown contributors (UTF.Unknown).

These libraries are used unmodified, as unchanged binaries from NuGet. Their source code is available at the URLs above. The license texts are at https://www.mozilla.org/MPL/2.0/ (OpenMcdf) and https://www.mozilla.org/MPL/1.1/ (UTF.Unknown). The MPL applies to these files only, not to Mailgrove's own code.

### Apache-2.0: PdfPig, SQLitePCLRaw

Licensed under the Apache License, Version 2.0. You may obtain a copy at https://www.apache.org/licenses/LICENSE-2.0. The software is distributed on an "AS IS" basis, without warranties or conditions of any kind.

### MIT components

Each MIT-licensed component above is distributed under the MIT License: permission is granted, free of charge, to use, copy, modify, merge, publish, distribute, sublicense and sell copies, provided that the copyright notice and the permission notice are included in all copies or substantial portions. The software is provided "as is", without warranty of any kind. The copyright notices are those of the respective authors, listed in each upstream repository.
