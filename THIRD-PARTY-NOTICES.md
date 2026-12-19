# Third-party notices

Device Advisor is released under the MIT License (see [LICENSE](LICENSE)), except `Installer/UI.wxs`,
`Installer/BundleTheme.xml` and `Installer/BundleTheme.wxl`, which are adapted from the WiX Toolset and stay under the Microsoft Reciprocal License (see
[Installer/LICENSE-MS-RL.txt](Installer/LICENSE-MS-RL.txt)).

The published `DeviceAdvisor.exe` is a self-contained single file. Besides Device Advisor's own code it contains the
components below, each under its own license.

| Component | Version | License | Source |
| --- | --- | --- | --- |
| .NET runtime and WPF | 8.0 | MIT | https://github.com/dotnet/runtime, https://github.com/dotnet/wpf |
| QuestPDF | 2025.7.4 | QuestPDF Community MIT License (text below) | https://www.questpdf.com, https://github.com/QuestPDF/QuestPDF |
| System.Management, System.ServiceProcess.ServiceController, System.DirectoryServices.AccountManagement, System.Diagnostics.EventLog, System.IO.Hashing | 8.0 | MIT | https://github.com/dotnet/runtime |
| Microsoft.Data.Sqlite | 8.0.8 | MIT | https://github.com/dotnet/efcore |
| SQLitePCLRaw (bundle_e_sqlite3, core, provider) | 2.1.6 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw |
| SQLite (e_sqlite3) | bundled by SQLitePCLRaw | Public domain | https://www.sqlite.org |
| Microsoft.WinGet.Client PowerShell module (Windows PowerShell half: `net48/`, the module manifest, its format file and `NOTICE.txt`), embedded for the Installer app | 1.29.380 | MIT | https://github.com/microsoft/winget-cli |
| Package data from the Windows Package Manager community repository (`winget-pkgs` manifests: names, publishers, versions, installer types, scopes, product codes), embedded as the Installer's catalog | 2026-12-03 | MIT | https://github.com/microsoft/winget-pkgs |

The Microsoft.WinGet.Client module's own `NOTICE.txt`, which lists the third-party components it carries and their
licenses, is kept unchanged inside the embedded module archive (`DeviceAdvisor/Installer/Data/client.zip` in the
source). The applications the Installer installs are downloaded by WinGet from the addresses their manifests list, are
not part of Device Advisor, and run under their publishers' own licenses and terms.

The MSI installer is built with the WiX Toolset 5.0.2 and carries WiX's standard dialogs and custom actions from the
WixToolset.UI.wixext and WixToolset.Util.wixext extensions. The setup exe carries the WiX Burn engine and WiX's
standard bootstrapper application (WixToolset.BootstrapperApplications.wixext). All are licensed under the Microsoft
Reciprocal License; their source is at https://github.com/wixtoolset/wix.

## QuestPDF

Device Advisor uses QuestPDF as an open-source project, which QuestPDF's licensing permits free of charge under its
Community MIT License. QuestPDF's own terms describe who else may use it for free (individuals, open-source projects,
non-profits, education, and companies under USD 1M annual gross revenue) and when a paid license is needed. If you
build on this source in a commercial setting, check https://www.questpdf.com/license/ for your own case. The license
text shipped with QuestPDF 2025.7.4:

> **QuestPDF Community MIT License**
>
> Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
> documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
> rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
> persons to whom the Software is furnished to do so, subject to the following conditions:
>
> The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
> Software.
>
> THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
> WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
> COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
> OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

## Tools Device Advisor downloads on request

The Scanners page can download vendors' one-time malware scanners (Microsoft, Kaspersky, Trellix, Malwarebytes,
HitmanPro, Emsisoft, ClamAV) and the Data recovery card can fetch recovery tools, only when you ask. They are not part
of Device Advisor, are not redistributed by this project, and run under their vendors' own licenses and terms.

## Trademarks

Belarc Advisor, Windows, Microsoft Defender and the other product names mentioned in this project are trademarks of
their owners. Device Advisor is an independent project and is not affiliated with or endorsed by any of them.
