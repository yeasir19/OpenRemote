# Third-Party Notices

**OpenRemote** has **zero external NuGet package dependencies** and zero bundled third-party JavaScript libraries. It is built entirely with first-party source code on top of the Microsoft .NET platform and Windows APIs.

---

## 1. Microsoft .NET 10, ASP.NET Core & WPF

- **Components Used:**
  - `Microsoft.NET.Sdk` (`.NET 10`)
  - `Microsoft.AspNetCore.App` (Kestrel HTTP/HTTPS, WebSockets)
  - `Microsoft.WindowsDesktop.App` (WPF, Windows Forms tray integration)
- **Repository:** https://github.com/dotnet/runtime / https://github.com/dotnet/aspnetcore / https://github.com/dotnet/wpf
- **License:** MIT License

---

## 2. Standard Platform & Web Technologies

- Pure C# implementations included directly in this repository:
  - ISO/IEC 18004 Level-H QR code SVG encoder (`QrSvgGenerator.cs`)
  - Win32 `SendInput`, Core Audio COM, and GDI+ screen capture interop
  - Vanilla HTML/CSS/JavaScript Progressive Web App client (`/client`)
- Licensed under the [MIT License](LICENSE).
