# New Eridu Proxy

> Multiple routes. One clean control room.

New Eridu Proxy is an unofficial, English-only Windows fork of [v2rayN](https://github.com/2dust/v2rayN) for users who need several proxy nodes online at the same time. Each node can run through its own mixed inbound port, keep an independent LAN access policy, and report live transfer rates plus daily traffic totals.

Keep Arcade as your default, start Metro and Video Store on their own ports, then stop Metro when its shift ends. Your default node, system proxy and TUN settings stay put.

## Highlights

- Run multiple selected nodes as independent core processes.
- Assign a dedicated mixed port to every node.
- Allocate new ports from the checked `40000-48999` range.
- Reorganize selected nodes into a conflict-checked consecutive port block.
- Enable LAN access per node instead of applying one global rule.
- View node status, live upload, live download, daily traffic, and total traffic in the server list.
- Use the traditional main local inbound on port `20808` when needed.
- Keep the main local inbound disabled by default with a dedicated switch beside TUN.
- Use an English-only interface for predictable font and layout behavior.
- Remove the Promotion menu and its external advertising link.

## Supported parallel cores

The current source supports **Xray** and **sing-box** for parallel listeners. Use a standard profile or a compatible custom outbound.

Full custom configurations manage their own listeners. An enabled, nonempty full configuration template also blocks parallel startup for that core.

## Quick start

1. Import or create your proxy nodes.
2. Select one or more rows with `Ctrl` or `Shift`.
3. Review the inline `LAN access` and `Mixed port` values.
4. Choose **Start selected**.
5. Use **Stop selected** or **Stop all** when those independent listeners are no longer needed.

Press `Enter` to set the default node. Selecting rows only changes the target of the next batch action.

**Organize selected** stops the selected nodes and assigns consecutive free ports in list order. They stay stopped until you choose **Start selected** again.

The default layout puts these five columns first. To reset a saved layout, right-click the list and choose **Restore default column layout**.

1. `LAN access`
2. `Status`
3. `Mixed port`
4. `Live upload`
5. `Live download`

## Listener behavior

| Listener | Default | Bind address | Purpose |
| --- | --- | --- | --- |
| Main local mixed inbound | Port `20808`, disabled | Existing global inbound setting | System proxy, TUN, or traditional single-node workflows |
| Parallel node inbound | Automatically assigned | `127.0.0.1` | Independent local access to one selected node |
| Parallel node with LAN access | Opt-in per node | `0.0.0.0` | Access from trusted devices on the local network |

Picked a busy port? When you apply a different port to a running node, the client checks reservations, TCP and UDP availability, and the new configuration before stopping the old listener. If any of those checks fail, the old port stays online.

After changing **LAN access**, choose **Start selected** to apply it. Reusing the same port requires stopping the current listener first.

> [!CAUTION]
> Enabling `LAN access` exposes that node's mixed listener to reachable network interfaces. Only enable it on a trusted network and protect the host with appropriate firewall rules.

## Traffic statistics

Each running parallel node reports live upload and download rates. Daily and lifetime totals are stored locally with the node profile. Daily counters reset when the local calendar date changes, and statistics are saved periodically as well as during a clean application shutdown.

Temporary parallel core configurations are removed when a node stops, when its core exits, and during cleanup after an interrupted previous session.

## Build from source

### Requirements

- Windows 10 or later
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- PowerShell
- Git with submodule support

Clone the repository and switch to the customized branch:

```powershell
git clone --recurse-submodules https://github.com/touka2014/NewEriduProxy.git
cd NewEriduProxy
git switch new-eridu-proxy
```

Download the pinned Xray and sing-box runtime assets. The script verifies both archives with SHA-256 before copying any files into the build tree:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\prepare-cores.ps1
```

Restore dependencies and build the Windows release:

```powershell
dotnet restore v2rayN\v2rayN.sln
dotnet build v2rayN\v2rayN.sln -c Release
```

The executable is produced at:

```text
v2rayN\v2rayN\bin\Release\net10.0-windows10.0.19041.0\NewEriduProxy.exe
```

Run the test suite with:

```powershell
dotnet test --project v2rayN/ServiceLib.Tests/ServiceLib.Tests.csproj -c Release
dotnet test --project v2rayN/v2rayN.WebAPI/Tests/v2rayN.WebAPI.Tests.csproj -c Release
```

After preparing the runtime cores, verify real parallel listeners with synthetic local traffic:

```powershell
dotnet run --project v2rayN\ServiceLib.RuntimeTests\ServiceLib.RuntimeTests.csproj -c Release
```

The runtime checks use a separate portable data directory and a local SOCKS test server. They exercise two Xray and two sing-box instances, per-node LAN bindings, occupied TCP/UDP ports, transfer statistics, daily counter reset, and process cleanup.

## Releases

The current prerelease is **v0.1.0-beta.2 — Signal Search**. It integrates v2rayN 7.25.6 and subsequent mainline fixes through `f07e3dc`. Each parallel sing-box node now has its own cache, and a failed subscription import preserves your existing profiles.

The self-contained Windows x64 package includes Xray `26.11.9` and sing-box `1.14.3`. The release page includes the ZIP, its SHA-256 checksum, and instructions for upgrading a portable installation. [Download Signal Search beta 2](https://github.com/touka2014/NewEriduProxy/releases/tag/v0.1.0-beta.2)

### Versioning and release names

New Eridu Proxy follows [Semantic Versioning](https://semver.org/):

- Major versions introduce incompatible changes or mark a new stable generation.
- Minor versions add compatible features or establish a new development milestone.
- Patch versions contain compatible fixes and refinements.
- Prerelease labels such as `beta.1` identify builds that still require wider testing.

Feature milestones may receive a release codename. Patch releases and prerelease builds normally inherit the codename of their parent milestone instead of creating a new name for every build.

The upstream base version is recorded separately in release notes and technical documentation. Historical integration tags such as [`new-eridu-v7.25.1-1`](https://github.com/touka2014/NewEriduProxy/tree/new-eridu-v7.25.1-1) remain available for traceability but are not New Eridu Proxy product versions.

## Branches and upstream updates

Start each fix, feature or upstream update from the latest `new-eridu-proxy` branch. Use a short-lived `fix/*`, `feature/*` or `upgrade/*` branch and retire it after the changes land.

We review changes from [v2rayN's mainline](https://github.com/2dust/v2rayN/tree/master), run the automated tests and smoke-test the Windows x64 portable build before merging.

Technical implementation notes are available in [CUSTOMIZATION.md](CUSTOMIZATION.md).

## Credits

New Eridu Proxy is built on the work of the [v2rayN maintainers and contributors](https://github.com/2dust/v2rayN). Core runtime credit belongs to the respective [Xray](https://github.com/XTLS/Xray-core), [sing-box](https://github.com/SagerNet/sing-box), and v2fly projects.

This community fork is not affiliated with or endorsed by the v2rayN maintainers, HoYoverse, or COGNOSPHERE. Its game-inspired identity is used for this independent customization project.

## License

This repository remains licensed under the [GNU General Public License v3.0](LICENSE), following the upstream v2rayN project.
