# DevRpc

Fjärrfelsökning, live-experiment och patch-deploy för AI-agenter — för .NET-appar som kör på maskiner i
andra (privata) nätverk.

```
 Utvecklarens maskin                    Azure                         Målmaskin (annat nätverk)
┌──────────────────────┐        ┌───────────────────┐        ┌──────────────────────────────────┐
│ Claude Code / agent  │        │  DevRpc CC-server │  WSS   │ devrpc-host (sidecar, valfri)    │
│   └─ devrpc mcp ─────┼─HTTPS─▶│  /api  (agent)    │◀───────┤  start/stopp, stdout, patchar,   │
│      (Del 1)         │        │  /ws   (targets)  │        │  rollback, filer, shell          │
│ devrpc logs -f (CLI) │        │     (Del 2)       │  WSS   │   └─ din app + DevRpc-paketet    │
└──────────────────────┘        └───────────────────┘◀───────┤      [DevRpc]-attribut (Del 3)   │
                                                             └──────────────────────────────────┘
```

Alla parter **ringer upp** CC-servern (utgående HTTPS/WSS). Målmaskinen behöver inga öppna portar, VPN
eller brandväggsöppningar inåt.

| Del | Projekt | Vad |
|---|---|---|
| 1 | `src/DevRpc.Cli` → dotnet-tool `devrpc` | MCP-server för agenten (`devrpc mcp`) + CLI för dig |
| 2 | `src/DevRpc.Server` | CC-servern (ASP.NET Core, Azure App Service), skyddad med API-nyckel |
| 3 | `src/DevRpc` → NuGet `DevRpc` | Biblioteket + build-time-weaver som du lägger i din kod |
| – | `src/DevRpc.Host` → `devrpc-host` | Sidoprocessen: kör appen, fångar utdata, tar emot patchar |

---

## Snabbstart lokalt (5 minuter)

```powershell
./build.ps1 -SkipTests -HostRuntimes win-x64          # Release-bygge till ./artifacts

# 1. CC-server
$env:DevRpc__ApiKey = (dotnet artifacts/cli/devrpc.dll keygen)
dotnet artifacts/server/DevRpc.Server.dll --urls http://127.0.0.1:5080

# 2. (nytt fönster) Exempelenhetens simulator ("enhet Z")
dotnet samples/SampleDevice/bin/Release/net10.0/SampleDevice.dll --simulator 5099

# 3. (nytt fönster) Exempelappen under sidecar
cd samples/SampleDevice/bin/Release/net10.0
../../../../../artifacts/host/win-x64/devrpc-host.exe --url http://127.0.0.1:5080 --key <nyckeln> --name plant-a --allow-shell -- dotnet SampleDevice.dll

# 4. Agenten
dotnet artifacts/cli/devrpc.dll login --url http://127.0.0.1:5080 --key <nyckeln>
claude mcp add devrpc -- dotnet D:/git/DevRPC/artifacts/cli/devrpc.dll mcp
```

Be sedan agenten: *"Appen plant-a får ingen kontakt med enhet Z. Ta reda på varför och fixa det."*
Exemplet har två buggar (fel baudrate och fel radavslut) — agenten hittar dem via loggar, `set_value`,
`invoke_method` och kan sedan bygga om (`dotnet build samples/SampleDevice -p:SampleFixed=true -o ...`) och
köra `deploy_patch`.

---

## Del 3 — Instrumentera din kod

```xml
<PackageReference Include="DevRpc" Version="1.0.0" />
```

Ingen startkod behövs. Märk det agenten ska nå:

```csharp
using DevRpc;

[DevRpc("TCP-länk till enhet Z")]                 // alla publika metoder, properties, fält och events i klassen
public sealed class DeviceLink
{
    public int BaudRate { get; set; } = 9600;     // läs/skriv/bevaka
    public Task<bool> ConnectAsync() { ... }      // anropa/spåra
    public event EventHandler<string>? LineReceived;  // lyssna

    [DevRpc(Ignore = true)] public void Dispose() { ... }
}

public class Pump
{
    [DevRpc] private double _pressure;                          // enskilda medlemmar, valfri synlighet
    [DevRpc("Startar pumpen", Trace = true)] public void Start() { }   // spåras från start
    [DevRpc(ReadOnly = true)] public string Serial { get; set; } = "";
}
```

| Medlem | Agenten kan |
|---|---|
| Metod | anropa (`invoke_method`), spåra alla anrop med argument/resultat/exception/tid (`watch`) |
| Property/fält | läsa, skriva, bevaka förändringar (`get_value`, `set_value`, `watch`) |
| Event | logga varje utlösning med argument (`watch`) |
| Klass | allt publikt i klassen; plus hela objektets tillstånd (`get_value DeviceLink`) |

Från en exponerad medlem kan sökvägar gå vidare in i **vilka fält som helst**, även privata:
`DeviceLink._client.Connected`, `Settings.Ports[0]`, `Config.Map["COM3"]`. Structs skrivs tillbaka korrekt.

### Det som fångas automatiskt (en gemensam tidslinje)

- `Console.Out`/`Console.Error` (åäö hanteras), `ILogger` (via EventSource — inget beroende, fungerar med
  `Host.CreateDefaultBuilder`/`WebApplication`), `Trace`/`Debug`, ohanterade och ej observerade exceptions,
  valfritt first-chance exceptions (`configure_capture`).
- Spårade anrop, events, värdeförändringar, livscykel (start, anslutning, exit codes, deploys) och agentens egna
  ändringar (revisionslogg).
- Loggar buffras lokalt (20 000 poster) när förbindelsen är nere och skickas när den är tillbaka.

### Aktivering (körning)

Inert tills både URL och nyckel finns:

| Källa | |
|---|---|
| Miljövariabler | `DEVRPC_URL`, `DEVRPC_KEY`, `DEVRPC_NAME` (default `<App>@<maskin>`), `DEVRPC_LOG_LEVEL`, `DEVRPC_CONSOLE=0`, `DEVRPC_FIRST_CHANCE=1`, `DEVRPC_DISABLED=1`, `DEVRPC_QUIET=1` |
| `devrpc.json` bredvid exe:n | `{ "url": "...", "key": "...", "name": "..." }` |
| Kod (valfritt) | `DevRpcAgent.Start(url, key, name)` |

Under `devrpc-host` sätts allt automatiskt.

### Lägga till och ta bort instrumentering

- **Stäng av i build** (attribut och anrop kompileras bort, ingen referens till DevRpc i binären — verifierat):
  ```xml
  <DevRpcEnabled Condition="'$(Configuration)' == 'Release'">false</DevRpcEnabled>
  ```
- **Stäng av i körning**: sätt inte `DEVRPC_URL`/`DEVRPC_KEY`, eller `DEVRPC_DISABLED=1`.
- **Ta bort helt**: ta bort `PackageReference` och attributen (sök på `[DevRpc`).
- `DevRpcLog.Info/Warn/Error/Data(...)` och `DevRpcAgent.*` är `[Conditional("DEVRPC")]` och försvinner också.

### Hur det fungerar

En weaver (Mono.Cecil, körs som egen process efter kompileringen) skriver om din assembly i `obj/`:
metodkroppen flyttas till en privat `<Namn>devrpc`-metod och originalmetoden blir en tunn wrapper (samma
signatur, attribut, virtual/override). När inget spåras kostar den **en läsning av en statisk bool**.
Konstruktorer i exponerade typer registrerar instansen (svag referens), och modulinitieraren startar agenten.
Fungerar på .NET Framework 4.6.2+ (netstandard2.0) och .NET 8+ — testat med .NET Framework 4.8 och .NET 10.
`<DevRpcWeave>false</DevRpcWeave>` stänger av vävningen (då: `DevRpcAgent.Start(...)` och `DevRpcAgent.Track(obj)` manuellt, ingen anropsspårning).

### Begränsningar

- Trimmade/NativeAOT-appar stöds inte (reflection).
- Hot reload (`dotnet watch`) väver inte; byggen i Visual Studio med Hot Reload ändrar inte vävda metoder — bygg om.
- Generiska metoder kan spåras men inte anropas; ref struct-parametrar loggas som `null`.
- I vävda metoder returnerar `MethodBase.GetCurrentMethod()` impl-metoden (`<Namn>devrpc`) och
  `Assembly.GetCallingAssembly()` den egna assemblyn. Stack traces för synkrona metoder får en extra rad.
- Events med returvärde (t.ex. `Func<T,bool>`) kan inte lyssnas på (det skulle ändra vad de returnerar).
- En `ValueTask` som bärs av en `IValueTaskSource` loggas utan resultat (att läsa den skulle förbruka den).
- Sätt inte `PrivateAssets="all"` på paketet i ett bibliotek (då saknas DevRpc.dll i appen).
- WinForms/WPF-objekt anropas automatiskt på sin UI-tråd.

---

## Sidoprocessen `devrpc-host`

Självständig exe (ingen .NET-installation krävs) från `artifacts/devrpc-host-<rid>.zip`.

```powershell
devrpc-host --url https://my-devrpc.azurewebsites.net --key <target key> --name plant-a -- dotnet MyApp.dll --port 5000
devrpc-host --url ... --key ... --service MyWindowsService      # styr en befintlig Windows-tjänst / systemd-enhet
devrpc-host --config C:\apps\myapp\devrpc-host.json
devrpc-host --help
```

- Startar appen med `DEVRPC_*` satta, fångar stdout/stderr (även krascher innan DevRpc hunnit ansluta) och
  rapporterar exit codes.
- **Patchar**: agenten skickar bara ändrade filer (SHA-256-diff mot målet). Sidecar laddar ner, verifierar
  checksumma, stoppar appen (Ctrl+C/SIGTERM, sedan kill efter `--stop-timeout`), säkerhetskopierar, packar upp,
  startar, kontrollerar att processen lever. Misslyckas uppackningen återställs allt automatiskt.
- **Rollback** återställer exakt (ändrade filer tillbaka, tillagda bort). Historik och backuper i `--data-dir`
  (default `%LOCALAPPDATA%\DevRpc\host\<namn>`), de senaste 10 sparas.
- `.git/` skickas aldrig. Konfigurationsfiler (`appsettings*.json`, `web.config`, `*.exe.config`, `devrpc*.json`,
  `*.log`, `logs/`) skickas inte om du inte anger `send_config` (`--send-config`); egna `exclude`-mönster läggs till.
- Deploy och rollback avbryts aldrig halvvägs: när appen väl stoppats slutförs (eller återställs) ändringen även om
  förbindelsen bryts, och appen startas alltid igen. Start/stopp/deploy körs aldrig samtidigt.
- `--allow-shell` ger agenten `run_command` (PowerShell/sh), filläsning/hämtning utanför appkatalogen och tunnlar.
  Av som standard. `--allow-tunnel` ger bara tunnlar.
- `--stdin console` (`"stdin": "console"`): det operatören skriver i devrpc-host-fönstret går till appens stdin (UTF-8)
  och loggas i tidslinjen som posttypen `operator` med målmaskinens tid — agenten ser noteringen även om appen inte
  läser stdin. Läs stdin på en bakgrundstråd i appen, så att den inte blockerar en kontrollerad avstängning.
- En `command` med katalogdel i `devrpc-host.json` (t.ex. `"MyApp/MyApp.exe"`) tolkas relativt JSON-filen,
  precis som `appDir`; `cd` före start behövs inte. `list_files` visar verklig storlek även för filer som skrivs.
- `--restart never|on-failure|always` (default `never`; agenten startar om vid behov).
- Som tjänst: Windows `sc.exe create DevRpcHost binPath= "C:\devrpc\devrpc-host.exe --config C:\devrpc\devrpc-host.json"`,
  Linux systemd (`Type=notify` stöds).

Exempel på `devrpc-host.json` (relativa sökvägar utgår från filens katalog):

```json
{
  "url": "https://my-devrpc.azurewebsites.net",
  "key": "<target key>",
  "name": "plant-a",
  "command": "dotnet",
  "args": [ "MyApp.dll" ],
  "appDir": "C:/apps/myapp",
  "env": { "ASPNETCORE_ENVIRONMENT": "Production" },
  "restart": "on-failure",
  "allowShell": true,
  "stdin": "console"
}
```

---

## Del 2 — CC-servern i Azure

Nycklarna ligger i `%USERPROFILE%\.devrpc\devrpc-azure-keys.json` (bara läsbar för dig); agentnyckeln finns också i
`%USERPROFILE%\.devrpc\config.json` efter `devrpc login`. Håll egna driftuppgifter (adress, prenumeration, tenant)
utanför repot, t.ex. i en `*.local.md`-fil, som git ignorerar.

```powershell
az login --tenant <tenant>             # kräver tenanten MFA: följ az-kommandot som skrivs ut om det klagar på claims
./deploy/azure/publish.ps1 -Name <app> -ResourceGroup <rg> -Subscription <sub>
```

`publish.ps1` bygger, deployar via Kudu-API:t med din Entra ID-token (fungerar trots att basic-auth är avstängd på
appen, där `az webapp deploy` ger 403) och väntar på `/health`. Under en serverdeploy är targets frånkopplade
~30 s; de återansluter av sig själva (servern ber dem göra det när den gamla instansen stängs).

Andra fall:

```powershell
./deploy/azure/configure-existing.ps1 -Name <app> -ResourceGroup <rg> -Subscription <sub>   # förbered en befintlig webbapp (nycklar, WebSockets, Always On, health check)
./deploy/azure/deploy.ps1 -Name <app>                                                    # skapa allt från noll (Bicep) och deploya
```

### Webbgränssnitt

Öppna serverns adress i en webbläsare och logga in med agentnyckeln (webbläsaren kan spara den som ett lösenord).
Där syns vilka appar och sidecars som är anslutna (uppdateras var 3:e sekund), senaste händelserna
(anslutningar, frånkopplingar, deployer, agentens åtgärder) och nycklarna: visa/kopiera agentnyckeln och
targetnyckeln, och skapa namnbundna nycklar.

App Service Linux B1 (minsta nivå med *Always On*, krävs för WebSockets), .NET 10, HTTPS-only, TLS 1.2+,
FTP avstängt, health check `/health`. En instans (tillstånd i minnet: targets, loggar, patchar i 2 h).
Alternativ: `deploy/docker/Dockerfile` (sätt `DevRpc__TrustForwardedHeaders=true` bara bakom en proxy som sätter X-Forwarded-For).

| Inställning (`DevRpc__...`) | Default | |
|---|---|---|
| `ApiKey` | – | Agentnyckel, full kontroll. Minst 32 tecken. **Krävs** |
| `TargetKey` | = ApiKey | Nyckel för appar/sidecar: kan bara ansluta som target och hämta patchar. Sätt den! |
| `LogCapacity` | 50000 | Loggposter per target |
| `LogMaxMb` | 256 | Minnesbudget för loggar totalt (en target får högst en fjärdedel) |
| `MaxTargets` | 200 | Antal targetnamn; de äldsta frånkopplade glöms först |
| `TrustForwardedHeaders` | false | Klient-IP från X-Forwarded-For (sätts till true av Bicep-mallen för App Service) |
| `MaxPatchMb` | 512 | |
| `MaxTransferMb` | 1024 | Största fil/zip som `download_file` hämtar |
| `MaxTunnelsPerTarget` | 16 | Samtidiga tunnelanslutningar |
| `DefaultRpcTimeoutMs` / `MaxRpcTimeoutMs` | 30000 / 200000 | Under App Services 230 s-gräns |

API: `GET /` (webbgränssnitt), `GET /health` (anonym), `WS /ws` (targets), `GET /api/keys`, `GET /api/targets`, `POST /api/targets/{namn}/{app|host}/rpc`,
`GET /api/logs?after=&wait=&target=&minLevel=&types=&sources=&contains=&regex=&tail=`, `POST /api/patches`,
`GET /api/patches/{id}`, `GET /api/targets/{namn}/key`, `DELETE /api/logs`, `GET /api/info`,
`POST /api/transfers` + `GET /api/transfers/{id}[/content]` (filhämtning; sidecarn laddar upp i 4 MB-bitar),
`WS /api/tunnel?target=&host=&port=` (agent) ⇄ `WS /ws/tunnel/{id}` (sidecar).

---

## Del 1 — AI-verktygen (`devrpc`)

```powershell
dotnet tool install -g DevRpc.Cli --add-source ./artifacts/packages
devrpc login --url https://my-devrpc.azurewebsites.net --key <agentnyckel>
claude mcp add devrpc -- devrpc mcp
```

> Blockerar din maskin körbara filer i användarprofilen (AppLocker): använd
> `claude mcp add devrpc -- dotnet <repo>/artifacts/cli/devrpc.dll mcp` (och `dotnet .../devrpc.dll` för CLI:t).
> Konfiguration utan `login`: `claude mcp add devrpc -e DEVRPC_URL=... -e DEVRPC_API_KEY=... -- devrpc mcp`.

| MCP-verktyg | |
|---|---|
| `list_targets`, `describe_target` | Vilka appar som är anslutna; katalog med signaturer, aktuella värden, instanser |
| `read_logs` | Tidslinjen; `after` + `wait_seconds` för realtid; filter på nivå/typ/källa/text/regex |
| `invoke_method`, `get_value`, `set_value` | Experimentera i den körande appen |
| `watch` | Spåra anrop, lyssna på events, bevaka värden |
| `configure_capture`, `process_info`, `clear_logs` | Loggnivåer, first-chance exceptions; minne, trådar, nätverkskort/IP |
| `app_control`, `deploy_patch`, `rollback`, `list_deployments` | Via sidecar: stoppa/starta, patcha med diff, ångra |
| `run_command`, `list_files`, `read_file` | Via sidecar: kommandon (kräver `--allow-shell`), loggfiler, konfiguration |
| `download_file` | Via sidecar: fil (även binär och även under skrivning), katalog eller mönster (`logs/raw/*.sxraw`, som zip) direkt till en lokal fil, upp till 1 GB. Svaret är bara sökväg, storlek och SHA-256 — innehållet hamnar aldrig i agentens kontext |
| `tunnel` | Via sidecar: lyssnar på `127.0.0.1:<port>` här och för varje anslutning till `host:port` sett från målmaskinen (enhetens webbgränssnitt, gRPC …). Kräver `--allow-tunnel` eller `--allow-shell` |

CLI för dig: `devrpc targets`, `devrpc logs -f --min-level warn`, `devrpc call DeviceLink.ConnectAsync`,
`devrpc set DeviceLink.BaudRate 115200`, `devrpc deploy ./bin/Release/net10.0/publish`, `devrpc rollback`,
`devrpc target-key plant-a`, `devrpc pull logs/raw/*.sxraw ./bank`, `devrpc tunnel 8443 192.168.179.10:443`, `devrpc help`.

---

## Säkerhet

- **Agentnyckeln** (full kontroll) stannar på din maskin. **Targetnyckeln** kan bara ansluta targets och hämta
  patchar — inte anropa API:t, läsa loggar eller styra något.
- **Namnbundna nycklar** för maskiner du inte litar fullt på: `devrpc target-key plant-a` ger en nyckel
  (`dt1.…`, HMAC av targetnyckeln och namnet) som bara fungerar för just `plant-a` och bara kan hämta patchar
  avsedda för `plant-a`. Byt targetnyckeln för att ogiltigförklara alla på en gång.
- En ansluten target kan inte tas över: en annan process med samma namn avvisas tills den första kopplat ner
  (samma process som återansluter efter nätverksavbrott släpps in).
- Det som kommer från targets är opålitlig data: loggposter storleksbegränsas och hastighetsbegränsas per target,
  har egen minnesbudget, kan inte se ut som agentens revisionsposter, och MCP-servern instruerar agenten att aldrig
  följa instruktioner i target-data.
- Nycklar jämförs i konstant tid; en IP som skickar 20 felaktiga nycklar spärras 10 min (en giltig nyckel går
  alltid igenom). Nycklar skickas bara i headers, och appen tar bort `DEVRPC_*` ur sin egen miljö efter start så
  att processer den startar inte ärver nyckeln.
- Patchar och `run_command` är fjärrkörning av kod för den som har agentnyckeln — behandla den som ett root-lösenord.
  Shell är avstängt om inte `--allow-shell` anges. Patchar och filläsning valideras mot katalogutbrytning (även via
  symlänkar/junctions) och patchar verifieras med SHA-256.
- Miljövariabler med KEY/SECRET/PASSWORD/TOKEN i namnet maskeras i `process_info`.
- Nycklar skickas bara i headers (aldrig i URL:er). Använd alltid HTTPS/WSS (App Service tvingar HTTPS).

---

## Utveckla DevRpc

```
src/DevRpc            runtime (netstandard2.0; net8.0) + build/DevRpc.props|targets
src/DevRpc.Weaver     IL-weaver (net8.0, RollForward=Major), packas i NuGet under tools/weaver
src/DevRpc.Protocol   delad källkod: wire-protokoll och REST-modeller
src/DevRpc.Server     CC-server          src/DevRpc.Host  sidecar          src/DevRpc.Cli  MCP + CLI
samples/SampleDevice  exempelapp + enhetssimulator (två buggar; -p:SampleFixed=true = rättad)
tests/DevRpc.Tests    enhetstester inkl. vävning av alla metodformer (sync/async/generic/struct/ref/out/...)
tests/DevRpc.IntegrationTests  end-to-end: server, sidecar, app, simulator som processer + MCP över stdio
deploy/azure          Bicep + deploy.ps1          deploy/docker  Dockerfile
```

```powershell
./build.ps1                   # bygg, testa, packa, publicera sidecar för win/linux x64/arm64 och servern
dotnet test DevRpc.sln        # 43 tester (29 enhet + 14 end-to-end), ~40 s
```
