# Third-Party Software Notices and Licenses

NOREA itself is released under the MIT License, copyright Christian Robecchi, 2026. The full text is in [LICENSE](LICENSE).

This project incorporates components governed by the following licenses:

---

## 1. Scintilla and Lexilla

License for Scintilla and Lexilla components used via `Scintilla5.NET`:

```text
Copyright 1998-2023 by Neil Hodgson <neilh@scintilla.org>
All Rights Reserved

Permission to use, copy, modify, and distribute this software and its
documentation for any purpose and without fee is hereby granted,
provided that the above copyright notice appear in all copies and that
both that copyright notice and this permission notice appear in
supporting documentation.

NEIL HODGSON DISCLAIMS ALL WARRANTIES WITH REGARD TO THIS
SOFTWARE, INCLUDING ALL IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS,
IN NO EVENT SHALL NEIL HODGSON BE LIABLE FOR ANY SPECIAL, INDIRECT OR
CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF
USE, DATA OR PROFITS, WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR
OTHER TORTIOUS ACTION, ARISING OUT OF OR IN CONNECTION WITH THE USE OR
PERFORMANCE OF THIS SOFTWARE.
```

---

## 2. Microsoft .NET Runtime and Windows Forms

Copyright (c) .NET Foundation and Contributors.
Licensed under the MIT License (https://github.com/dotnet/runtime/blob/main/LICENSE.TXT).

---

## 3. SSH.NET

WinSCPREA uses SSH.NET 2026.0.1 for SFTP and SSH host-key verification. SSH.NET is licensed under the MIT License:

```text
The MIT License (MIT)

Copyright (c) 2010-2026 Renci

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
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.
```

---

## 4. CLI-Anything

The WinSCPREA agent harness incorporates CLI-Anything's `ReplSkin` and skill-generation utility from [HKUDS/CLI-Anything](https://github.com/HKUDS/CLI-Anything). These components are licensed under Apache License 2.0; the full license text is included at `WinSCPREA/agent-harness/CLI_ANYTHING_LICENSE.txt`.

---

## 5. YamlDotNet

SettleREA.Core uses YamlDotNet 18.1.2 for YAML frontmatter validation and read-only Obsidian `.base` import. YamlDotNet is licensed under the MIT License:

```text
The MIT License (MIT)

Copyright (c) 2008-2025 Antoine Aubry and contributors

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
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.
```

---

## 6. Microsoft.Data.Sqlite, SQLitePCLRaw and SQLite

EverythingREA.Core uses `Microsoft.Data.Sqlite` 10.0.16 (with transitive `SQLitePCLRaw.bundle_e_sqlite3` and native `e_sqlite3` with FTS5) for opt-in local full-text content indexing:

- **Microsoft.Data.Sqlite**: Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (`https://github.com/dotnet/efcore/blob/main/LICENSE.txt`).
- **SQLitePCLRaw.bundle_e_sqlite3**: Copyright (c) Eric Sink / SourceGear. Licensed under the Apache License 2.0 (`https://github.com/ericsink/SQLitePCL.raw/blob/master/LICENSE`).
- **SQLite (`e_sqlite3`)**: Dedicated to the Public Domain (`https://www.sqlite.org/copyright.html`).

---

## 7. LocalSend Protocol Specification and ASP.NET Core / Kestrel

SendREA implements an independent client/server compatible with the **LocalSend Protocol v2.2** specification (and v1.19.1 security/DTO conventions) using the built-in ASP.NET Core / Kestrel HTTP/TLS server:

- **LocalSend Protocol Specification** (`localsend/protocol`, commit `62bd3406ec80d62f2ed46269cdc06c4dcc391083`): Copyright (c) Tienisto and LocalSend contributors. Licensed under the Apache License 2.0 (`https://github.com/localsend/protocol/blob/main/LICENSE`). No LocalSend source code is copied or embedded.
- **ASP.NET Core / Kestrel** (`Microsoft.AspNetCore.App`): Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (`https://github.com/dotnet/aspnetcore/blob/main/LICENSE.txt`).

---

## 8. PdfPig (EverythingREA Phase 2)

EverythingREA.Core / EverythingREA.DocWorker uses `PdfPig` 0.1.16 (`UglyToad.PdfPig`) exclusively for opt-in native-text extraction from PDF documents inside an isolated worker process (no rendering, JavaScript, forms, attachments, or OCR):

- **PdfPig**: Copyright (c) UglyToad and contributors. Licensed under the Apache License 2.0 (`https://github.com/UglyToad/PdfPig/blob/master/LICENSE`).
- **DOCX extraction**: implemented directly using built-in .NET `System.IO.Compression.ZipArchive` and `System.Xml.XmlReader` (DTD prohibited, null resolver, no disk extraction, MIT-licensed .NET runtime).
