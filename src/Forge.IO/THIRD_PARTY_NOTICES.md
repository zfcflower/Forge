# Provenance notes — `Forge.IO`

This file records third-party material adapted inside `Forge.IO` and the license it came from. No upstream source file is
copied verbatim, no upstream project is referenced, and no NuGet package was added for it.

## ACP client — CodeAlta

- Project: `CodeAlta/CodeAlta` (<https://github.com/CodeAlta/CodeAlta>, BSD-2-Clause).
- What was adapted, in `src/Forge.IO/Antigravity/`: the shape of a JSON-RPC peer over newline-delimited ACP
  (`AcpJsonRpcTransport`: request correlation with a timeout that cancels the request on the wire, one serialized write path,
  a single read loop handing notifications and server requests to the client), the client/process split (`AcpClient`,
  `AcpProcess`: protocol on stdout, a bounded stderr tail, the process tree killed on disposal), and the
  `$/cancel_request`/`session/cancel` handling. The code was rewritten against Forge's own logging, process-runner, tool and
  approval contracts; the byte-oriented line pump and the direct reading of the few messages this client needs are Forge's.
- What was **not** taken here: the agent server (`AcpAgentServer`, `AcpAgentBase`), the installer/registry/release/sandbox layer, the
  registry catalogue, the generated DTO surface (hundreds of files for the whole schema), the MCP/auth/elicitation/provider and
  quota extensions, and the CodeAlta plugin that turns an ACP agent into a provider. The installer, registry reading and the
  provider-side kernel are no longer absent from the product: they live in `src/Forge.Acp/` and are recorded in
  `src/Forge.Acp/THIRD_PARTY_NOTICES.md` (same BSD-2 source and notice). `Forge.IO` keeps only the delegation channel.
- Copyright notice:

```
Copyright (c) 2026, Alexandre Mutel
All rights reserved.

Redistribution and use in source and binary forms, with or without modification, are permitted provided that the following
conditions are met:

1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following
   disclaimer in the documentation and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING,
BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT
SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS
INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING
NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```
