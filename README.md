# MapPoly

MapPoly is a .NET MAUI app (Android first) that shows a live map you can stack layers on:
weather radar (including a 20-minute loop), weather warnings, storm outlooks, wildfires, satellite heat spots, USGS 3DEP topography and Meshtastic mesh radio nodes.
Tap **Layers** to pick a base map and turn each data layer on or off. Tap **◎** to show where you are.

## Get the APK

- **Releases:** open the [Releases page](../../releases), download `MapPoly-x.y.z.apk` from the newest release and open it on your Android phone. Android will ask you to allow installs from your browser or file manager the first time.
- **Latest build from `main`:** every push to `main` builds an APK. Open the [Actions tab](../../actions/workflows/android.yml), pick the newest green run and download the `MapPoly-apk-…` artifact (a zip with the APK inside).

To publish a new release, either:

- open **Actions → Android APK → Run workflow**, type a version such as `0.2.0` and run it, or
- push a tag that starts with `v` (`git tag v0.2.0` then `git push origin v0.2.0`).

The workflow builds the APK and attaches it to a GitHub release named after the version.

## Layers

All layers are listed in [`Resources/Raw/layers.json`](Resources/Raw/layers.json), so adding or changing one usually needs no code. See [docs/LAYERS.md](docs/LAYERS.md).

### Base maps (pick one)

| Layer | Source | Key needed |
| --- | --- | --- |
| OpenStreetMap | tile.openstreetmap.org | No |
| Satellite imagery | Esri World Imagery | No |
| Topographic | Esri World Topo Map | No |
| USGS Topo (US only) | USGS The National Map | No |
| OpenTopoMap | opentopomap.org | No |
| Dark | CARTO dark basemap | No |

### Terrain

| Layer | Source | Updates | Key needed |
| --- | --- | --- | --- |
| Topography (LiDAR) | USGS 3D Elevation Program (3DEP) bare-earth DEM via the 3DEP Elevation ImageServer. Tinted hillshade for the visible area, plus elevation contours traced from the DEM. Index contours are labeled in feet. Shown from zoom 10. Where 3DEP has no coverage the layer stays empty and says so | as you pan | No |

### Map overlays

| Layer | Source | Key needed |
| --- | --- | --- |
| Roads | Esri World Transportation reference layer | No |
| Place names and borders | Esri World Boundaries and Places reference layer | No |

### Weather

| Layer | Source | Updates | Key needed |
| --- | --- | --- | --- |
| Radar, US (NEXRAD) | Iowa Environmental Mesonet NEXRAD base reflectivity composite | every 5 min | No |
| Radar loop, last 20 minutes (US) | Same IEM NEXRAD composite, animated through the frames from the last 20 minutes (5-minute cadence, usually 5 frames). A timestamp on the map shows the frame being drawn | every 5 min | No |
| Radar, worldwide | RainViewer public API (past radar, zoom detail stops at level 7) | every 10 min | No |
| Radar loop, last 20 minutes (worldwide) | RainViewer past frames covering the last 20 minutes (10-minute cadence, usually 3 frames) | every 10 min | No |
| Rainfall, last 24 hours (US) | NOAA MRMS 24-hour precipitation estimate (radar plus gauges) via Iowa Environmental Mesonet. Shows a color key in inches | every 15 min | No |
| Weather stations, airports (US) | Iowa Environmental Mesonet current observations, ASOS airport stations reporting in the last 3 hours. Dots are colored by temperature; temperature and today's rain show as labels from zoom 7; tap for full readings | every 10 min | No |
| Road weather stations (US) | Iowa Environmental Mesonet current observations, state DOT road weather (RWIS) stations, same display, plus road surface temperature when reported | every 10 min | No |
| Citizen weather stations (CWOP) | NOAA MADIS public surface data, Citizen Weather Observer Program (provider APRSWXNET), newest report in the last hour for the area on screen. Shown from zoom 7. Same temperature colors and tap details as the other stations | every 10 min | No |
| Weather warnings and watches | National Weather Service active alerts (api.weather.gov), alerts that have a drawn area | every 3 min | No |
| Severe storm outlook, today | NOAA Storm Prediction Center Day 1 categorical outlook | every 30 min | No |
| Temperature, wind, clouds, precipitation | OpenWeatherMap weather map tiles | every 30 min | **Yes**, free |

### Fire

| Layer | Source | Updates | Key needed |
| --- | --- | --- | --- |
| Wildfire incidents (US) | NIFC WFIGS current incident locations | every 10 min | No |
| Wildfire perimeters (US) | NIFC WFIGS current interagency perimeters (shown from zoom 5) | every 15 min | No |
| Satellite heat spots | VIIRS thermal hotspots (NASA FIRMS) via Esri Living Atlas (shown from zoom 5) | every 15 min | No |

### Earthquakes

| Layer | Source | Updates | Key needed |
| --- | --- | --- | --- |
| Earthquakes, magnitude 3.5 and up | USGS earthquake catalog, worldwide, past 7 days. Circle size follows magnitude and color shows age (past hour, day, week). Tap for place, time, depth, felt reports and a link to the USGS event page | every 5 min | No |

### Meshtastic

| Layer | Source | Updates | Key needed |
| --- | --- | --- | --- |
| Meshtastic nodes | [meshmap.net](https://meshmap.net) `nodes.json`, nodes that report position over public MQTT | every 5 min | No |

Nodes not heard from in 24 hours are hidden (change this in Settings). Routers and repeaters are drawn larger and blue. You can point the app at another node list with the same format in Settings.

## API keys

Only the OpenWeatherMap layers need a key.

1. Sign up for a free account at [openweathermap.org](https://openweathermap.org/), then copy a key from the **API keys** tab of your account. New keys can take a little while to start working.
2. Either type it into the app under **Layers → Settings**, or add it as a repository secret named `OPENWEATHERMAP_API_KEY` (Settings → Secrets and variables → Actions) so the build puts it into the APK.

A key built into the APK can be pulled out by anyone who has the APK, so only use the secret while the releases stay private to people you trust.

## Signing (so updates install over older versions)

Without signing secrets the workflow signs each APK with a new throwaway debug key, so Android may refuse to install a newer build over an older one until the old one is uninstalled. To use a stable key, create a keystore once on your own computer:

```bash
keytool -genkeypair -v -keystore mappoly.keystore -alias mappoly -keyalg RSA -keysize 2048 -validity 10000
```

Then add these repository secrets: `ANDROID_KEYSTORE_BASE64` (the keystore file, base64 encoded), `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS` (for example `mappoly`) and `ANDROID_KEY_PASSWORD`. Keep the keystore file backed up and out of the repository.

## Building locally

Needs the .NET 10 SDK and the MAUI Android workload (`dotnet workload install maui-android`).

```bash
dotnet test MapPoly.Tests/MapPoly.Tests.csproj
dotnet build -f net10.0-android
dotnet publish MapPoly.csproj -c Release -f net10.0-android -p:TargetFrameworks=net10.0-android -p:AndroidPackageFormat=apk -o artifacts
```

## How it works

- The map is [Leaflet](https://leafletjs.com) 1.9.4, bundled in `Resources/Raw/map`, running in a MAUI `WebView`.
- The .NET side (`MainPage.xaml.cs`, `Services/`) owns the layer list, settings and all data downloads, then hands data to the page through `window.MapPoly` in `Resources/Raw/map/map.js`. Downloading in .NET avoids browser cross-origin limits and lets the app send a proper User-Agent (required by api.weather.gov).
- Radar loops fetch the provider's recent frame list, keep the frames that cover the last 20 minutes, and animate them on the map. US frames come from IEM every 5 minutes; worldwide frames come from RainViewer every 10 minutes. The live radar layers stay separate and still show only the newest image.
- The topography layer asks the USGS 3DEP ImageServer for a bare-earth DEM and a tinted hillshade of the visible area, traces contours in feet, and caches that result so small pans reuse it.
- Fire and Meshtastic data are requested for the area on screen and reload as you pan and zoom.

## Data terms

These services are free for reasonable use. Check their terms before sharing the app widely:
OpenStreetMap tile usage policy, Esri basemap terms, CARTO basemap terms, RainViewer (free API is for personal and educational use, 100 requests per minute per IP), NWS/NOAA (public domain), USGS 3DEP (public domain), NIFC and NASA FIRMS (public), meshmap.net (community service, please keep the refresh interval reasonable).

Leaflet is BSD-2-Clause licensed (`Resources/Raw/map/LEAFLET-LICENSE.txt`).
