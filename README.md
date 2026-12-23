# Blender RenderServer (.NET 10 `.slnx`)

[![CI](https://github.com/JanikDohrmann/RenderServer/actions/workflows/ci.yml/badge.svg)](https://github.com/JanikDohrmann/RenderServer/actions/workflows/ci.yml)

A distributed **Single- & Multi-Node LAN Render Server** for **Blender (Cycles 4.x & 5.x)** built on **.NET 10**, **ASP.NET Core Minimal API**, **Blazor Interactive Server Dashboard**, **Scalar OpenAPI Documentation**, and **SQLite (EF Core 10, WAL)**.

- Architecture & security specification: [docs/CONCEPT.md](docs/CONCEPT.md)
- Multi-node architecture (Controller + Worker Nodes, leasing, fencing, scene cache): [docs/CONCEPT_MULTI_NODE.md](docs/CONCEPT_MULTI_NODE.md)
- Release history & changes: [CHANGELOG.md](CHANGELOG.md)

## Solution Structure

- `src/RenderServer.Contracts` – DTOs, enums, and SSE live event contracts (jobs, nodes, system)
- `src/RenderServer.Domain` – Core entities (`RenderJob`, `RenderTask`, `RenderAttempt`, `RenderNode`, `RenderValidationAttempt`, `JobArtifact`, `JobEvent`), `FramePlanner`, and state-machine rules
- `src/RenderServer.Application` – Use cases, startup-validated options (`MultiNodeOptions`, `BlenderOptions`, `StorageOptions`, `SecurityOptions`), and service abstractions
- `src/RenderServer.Execution` – Reusable Blender execution library (process runner, profile resolver, Windows Job Object / Restricted Token, `render_override.py`, `SafeZipExtractor`, `BlendFileValidator`, `ImageHeaderInspector`)
- `src/RenderServer.Infrastructure` – EF Core 10 (SQLite with `WAL` and mandatory integrity-checked pre-migration backups), immutable scene & artifact storage, fencing/leasing scheduler, capability matcher, live-reloading secret store, and background workers
- `src/RenderServer.Web` – Central controller host (Client Minimal API with `X-Api-Key`, Node API with `X-Node-Token`, Blazor dashboard with cookie login & antiforgery, public OpenAPI/Scalar docs at `/docs`, SSE, health checks, optional local render worker, Windows Service)
- `src/RenderServer.NodeAgent` – Standalone multi-node worker agent (pull model over HTTPS, client-side lease guard & watchdog, canonical LRU scene cache, DPAPI/`chmod 600` token store, Windows Service / Linux `systemd`)
- `tests/RenderServer.UnitTests` & `tests/RenderServer.IntegrationTests` – xUnit suite with 87 automated tests (unit, API, crash recovery, multi-node fencing, EF Core model drift, and real Blender CLI tests)

## Quick Start (Controller)

1. **Configure Blender profiles:** Adjust the paths to your installed `blender` / `blender.exe` binaries in `src/RenderServer.Web/appsettings.json`. For a **Controller-Only** deployment without any local Blender installation, set `MultiNode:EnableLocalRenderWorker = false`.
2. **Set the team dashboard password** (stored as a salted PBKDF2 hash in `secrets/auth.json`):
   ```powershell
   dotnet run --project src/RenderServer.Web -- --setup-password "YourStrongPassword123!"
   ```
3. **Create an API key for REST clients** (stored as a SHA-256 hash; active and revocable immediately without restarting):
   ```powershell
   dotnet run --project src/RenderServer.Web -- --create-api-key "Workstation-01"
   ```
4. **Start the server (local or LAN):**
   ```powershell
   # Standard local start
   dotnet run --project src/RenderServer.Web

   # LAN development profile (http://0.0.0.0:5000)
   dotnet run --project src/RenderServer.Web --launch-profile http-lan
   ```
   - Blazor Dashboard: `http://localhost:5000` (Nodes overview: `/nodes`)
   - Public Online API Documentation (Scalar / OpenAPI): `http://localhost:5000/docs`

## Connecting Additional Render Nodes (`RenderServer.NodeAgent`)

1. **Create a node token on the controller:**
   ```powershell
   dotnet run --project src/RenderServer.Web -- --create-node-token "render-node-01"
   ```
2. **Configure `src/RenderServer.NodeAgent/appsettings.json` on the worker machine** (`ControllerBaseUrl`, `NodeName`, `Blender:Profiles`, and optionally `TrustedCertificateThumbprint`), then store the token securely:
   ```powershell
   dotnet run --project src/RenderServer.NodeAgent -- --setup-token "<rsn_...>"
   ```
3. **Start the NodeAgent:**
   ```powershell
   dotnet run --project src/RenderServer.NodeAgent
   ```

## Production Windows Service & HTTPS Setup

A complete production template configuring Kestrel with an HTTP redirect port (`5000`), HTTPS listener (`5001`), and TLS certificate is provided in `src/RenderServer.Web/appsettings.Production.example.json` (copy to `appsettings.Production.json` and configure your certificate path/password; `appsettings.Production.json` is excluded via `.gitignore`).

Recommended setup for unattended Windows Service operation:

1. **Create two restricted local accounts:** e.g., `RenderWebSvc` (for the `BlenderRenderServer` Windows Service) and `RenderBlenderSvc` (configured as `Blender:ExecutionUsername`).
2. **Apply NTFS permissions (`icacls`):**
   - `secrets/` & `data/renderserver.db`: restricted to `RenderWebSvc` and Administrators (no access for `RenderBlenderSvc`).
   - `data/jobs/.../package/`: read access for `RenderBlenderSvc`.
   - `data/jobs/.../attempts/`: write access for `RenderBlenderSvc`.
3. **Store the `RenderBlenderSvc` password encrypted via DPAPI:**
   ```powershell
   RenderServer.Web.exe --setup-blender-account-password "<Password>" --machine-scope
   ```
4. **Register as a Windows Service:**
   ```powershell
   sc.exe create BlenderRenderServer binPath= "C:\Program Files\RenderServer\RenderServer.Web.exe" start= auto
   ```

## Build, Tests & Releases

```powershell
dotnet build RenderServer.slnx -c Release
dotnet test RenderServer.slnx -c Release
```

### Self-Contained Release Packages

Pushing a version tag (e.g., `git tag v1.0.0 && git push origin v1.0.0`) triggers [release.yml](.github/workflows/release.yml) to verify all tests, build directly executable self-contained packages (no `.NET` installation required on target machines), generate `SHA256SUMS.txt`, and publish a GitHub Release:

- `RenderServer-Controller-<version>-win-x64.zip`
- `RenderServer-NodeAgent-<version>-win-x64.zip`
- `RenderServer-NodeAgent-<version>-linux-x64.tar.gz`
