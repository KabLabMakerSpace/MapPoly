# Adding or changing layers

The Layers panel is built from `Resources/Raw/layers.json`. Each entry:

| Field | Meaning |
| --- | --- |
| `id` | Unique id. Also used to remember whether the layer is on. |
| `name` | Text shown in the Layers panel. |
| `group` | Panel section. `Base maps` entries are mutually exclusive; `Map overlays` draw above weather tiles. |
| `kind` | `base` (base map tiles), `tile` (transparent tile overlay), `rainviewer` (RainViewer radar, URL is the weather-maps.json index), `radarloop` (animated radar covering `windowMinutes`, default 20), `geojson` (GeoJSON from a URL), `meshtastic` (meshmap.net-style nodes.json), `stations` (Iowa Environmental Mesonet `currents.geojson`; fetched once, then filtered to the visible area), `madis` (NOAA MADIS public surface query in CSV; the URL takes `{south}` `{west}` `{north}` `{east}` for the visible area plus a margin), `topography` (USGS 3DEP bare-earth elevation for the visible area: tinted hillshade plus contours labeled in feet). |
| `url` | Tile template (`{z}`, `{x}`, `{y}`, optional `{s}`) or data URL. Placeholders: `{bbox}` = visible area as `west,south,east,north`; `{apiKey}` = the key named by `requiresKey`; `{t}` = a changing number that forces fresh tiles on refresh; `{since:168h}` = that many hours ago as a UTC time (for services that take a start time). |
| `subdomains` | Letters for `{s}`, for example `abc`. |
| `attribution` | Credit shown in the map corner. |
| `style` | For `geojson`: `nwsAlerts`, `spcOutlook`, `fireIncident`, `firePerimeter`, `hotspot`, `stations` (temperature-colored station dots), `earthquake` (USGS earthquake GeoJSON). Anything else uses a plain blue style with a generic popup. Styles live in `map.js`. |
| `opacity` | 0 to 1 for tile overlays. |
| `maxNativeZoom` | Highest zoom the tile server has; the map stretches tiles beyond it. |
| `zIndex` | Order within tile overlays. |
| `minZoom` | Data layers only load at or above this zoom. |
| `refreshSeconds` | How often the layer reloads while on (minimum 60). |
| `usesBbox` | Reload when the map moves (for `{bbox}` URLs and Meshtastic). |
| `requiresKey` | Name of a key from Settings. Currently `OpenWeatherMap`. |
| `defaultOn` | On the first time the app runs. For base maps, the default base map. |
| `legend` | Optional color key shown in the lower left while the layer is on: `{ "title": ..., "stops": [{ "label": ..., "color": "#RRGGBB" }], "note": ... }`. Layers with the same title share one key. |
| `radarSource` | For `radarloop`: `iem` (US NEXRAD composites every 5 minutes) or `rainviewer` (worldwide frames every 10 minutes). |
| `windowMinutes` | For `radarloop`: how far back the loop covers. Default 20. Frames are chosen from the provider's real cadence, so 20 minutes is typically 5 IEM frames or 3 RainViewer frames. |

ArcGIS feature services work as `geojson` layers with a query URL ending in `&f=geojson` and `geometry={bbox}&geometryType=esriGeometryEnvelope&inSR=4326&outSR=4326`.
