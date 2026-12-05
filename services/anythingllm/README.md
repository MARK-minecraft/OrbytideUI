# AnythingLLM headless engine (vendored)

This folder is the bundled AnythingLLM runtime that OrbytideUI starts as its knowledge
engine. It is source, not a copy of the reference checkout: the app never looks for
`anything-llm-master` at runtime.

- Upstream: <https://github.com/Mintplex-Labs/anything-llm>
- Version: **1.20.0** (see `server/package.json`; no commit can be proven, see `UPSTREAM.json`)
- License: MIT, Copyright (c) Mintplex Labs Inc. — `LICENSE` here, also shipped in
  `prototype/licenses/anythingllm`.

## What is inside

```
services/anythingllm/
├─ server/          Express API, Prisma schema + migrations + seed, agents, jobs
├─ collector/       document parsing service (pdf/docx/xlsx/epub/mbox/audio/image/txt)
├─ patches/         0001 bind loopback, 0002 headless static skip, 0004 immutable epub2 tarball,
│                   0005 no secrets in the install dir, 0006 collector hotdir, 0007 DATABASE_URL,
│                   0008 embedding model mirror, 0009 vector search without a chat provider
├─ prepare.ps1      install frozen deps + generate Prisma client
├─ refresh.ps1      re-copy from a clean upstream tree and reapply patches
└─ UPSTREAM.json    provenance, tree hashes, exclusion list, patch registry
```

Never present here, by design: `frontend/`, `server/public/`, `node_modules/`,
`storage/`, `hotdir/`, `.env`, models, logs, tests, user data.

## Prepare the runtime

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
.\prepare.ps1                 # production deps + Prisma client
.\prepare.ps1 -WithDev        # also devDependencies, needed for lint
.\prepare.ps1 -SkipInstall    # reuse node_modules, regenerate Prisma only
.\prepare.ps1 -Clean          # delete node_modules first
.\prepare.ps1 -Offline        # use only the existing Yarn cache, no network
.\prepare.ps1 -Registry https://registry.npmmirror.com   # slow/blocked npmjs
```

The script refuses Node < 18.12.1, uses `yarn install --frozen-lockfile --ignore-scripts`,
and never runs `yarn setup` (that one pulls the frontend). Native packages use their locked
prebuilt binaries; Prisma generate is the only install-time code run explicitly by the script.
It writes `.build/prepared.json`
with the resolved versions and lockfile hashes. `-Registry` changes only the download
source, never the versions: the lockfile still pins every tarball hash, and the mirror
is also used for the Prisma engine download.

`prepare.ps1` needs network access the first time (yarn registry + Prisma engines), unless
`-Offline` is used with a complete Yarn cache and previously generated Prisma engine.
Puppeteer's Chromium download is always skipped; link-scraping browser setup belongs to phase 06.
No `node_modules`, Prisma engine binary, browser, or `node.exe` is ever committed.

## Run it headless

Environment the launcher is expected to set:

| variable | meaning |
| --- | --- |
| `SERVER_PORT` / `COLLECTOR_PORT` | free loopback ports chosen by the host |
| `SERVER_HOST` | defaults to `127.0.0.1` (patch P-001) |
| `HEADLESS=true` | skips the static/UI mount (patch P-002) |
| `DISABLE_SWAGGER_DOCS=true` | upstream switch; keeps `/api/docs` off |
| `DISABLE_TELEMETRY=true` | no outbound telemetry |
| `STORAGE_DIR` | documents, vector cache, generated images, uploads |
| `DATABASE_URL` | absolute `file:` URL of the Prisma database inside the user data root (patch P-007) |

Smoke test (installs nothing, uses a temporary `STORAGE_DIR` and temporary ports):

```powershell
..\..\tools\smoke-headless.ps1
```

## Patches

The patches make a desktop build safe, quiet and self-contained. None of them changes
retrieval, chat or the document semantics; they only change *where* things live and *how*
the processes bind.

| id | file | change |
| --- | --- | --- |
| P-001 | `server/utils/boot/index.js`, `collector/index.js` | `listen(port, host)`; default loopback, `SERVER_HOST` / `COLLECTOR_HOST` override |
| P-002 | `server/index.js` | `HEADLESS=true` skips `public/` and the MetaGenerator fallback |
| P-003 | `server/utils/helpers/updateENV.js` | the `.env` dump goes to `<STORAGE_DIR>/runtime.env` instead of the install dir, so no `SIG_KEY` / `SIG_SALT` is written beside the sources (`0005`) |
| P-004 | `collector/package.json`, `collector/yarn.lock` | same epub2 commit via immutable codeload tarball; no `git ls-remote #main` |
| P-006 | `collector/utils/constants.js`, `collector/utils/files/index.js` | the collector watches `COLLECTOR_HOTDIR` (the user data root) instead of its own install tree, and wipes the same folder |
| P-007 | `server/prisma/schema.prisma`, `server/utils/prisma/index.js`, `server/prisma/seed-bootstrap.mjs`, `server/endpoints/system.js` | the database location comes from `DATABASE_URL` (an absolute path in the user data root) instead of the hardcoded `file:../storage/anythingllm.db`; the profile-picture delete path follows `STORAGE_DIR` |
| P-008 | `server/utils/EmbeddingEngines/native/index.js` | the embedding model can be downloaded from `EMBEDDING_MODEL_HOST` when the Hugging Face hub is unreachable |
| P-009 | `server/endpoints/api/workspace/index.js` | `/workspace/:slug/vector-search` falls back to the embedding engine when no chat provider can be built, instead of answering 500 |

Reapply after re-vendoring:

```powershell
.\refresh.ps1 -Reference C:\path\to\anything-llm -ApplyPatches
```

P-007 changes the Prisma schema, so the client has to be regenerated afterwards:

```powershell
.\prepare.ps1 -SkipInstall
```

## Known gaps

- `swagger/` stays because the API modules `require` it. The UI is turned off with the
  upstream `DISABLE_SWAGGER_DOCS=true` switch, and the app never navigates to `/api/docs`.
