// MapPoly map page. The .NET app drives this page through window.MapPoly:
// it tells the page which layers to show and hands it data; the page only draws.
(function () {
  'use strict';

  var map = L.map('map', {
    zoomControl: false,
    worldCopyJump: true,
    preferCanvas: true,
    closePopupOnClick: false,   // taps are handled below, see "Taps"
    minZoom: 2
  }).setView([39.5, -98.35], 4);

  L.control.zoom({ position: 'bottomright' }).addTo(map);
  L.control.scale({ position: 'bottomleft' }).addTo(map);
  map.attributionControl.setPrefix('<a href="https://leafletjs.com">Leaflet</a>');

  // Color keys for layers that have one. Layers sharing a title share one key.
  var legends = {};   // layer id -> legend definition
  var radarBadges = {};   // layer id -> { time, index, count }
  var legendBox = L.control({ position: 'bottomleft' });
  legendBox.onAdd = function () {
    var div = L.DomUtil.create('div', 'mp-legends');
    div.style.display = 'none';
    L.DomEvent.disableClickPropagation(div);
    return div;
  };
  legendBox.addTo(map);
  function drawLegends() {
    var div = legendBox.getContainer();
    var seen = {}, html = '';
    Object.keys(legends).forEach(function (id) {
      var lg = legends[id];
      if (!lg || seen[lg.title]) return;
      seen[lg.title] = true;
      html += '<div class="mp-legend"><div class="mp-legend-title">' + esc(lg.title) + '</div><div class="mp-legend-row">';
      (lg.stops || []).forEach(function (st) {
        html += '<div class="mp-legend-stop"><span style="background:' + esc(st.color) + '"></span><small>' + esc(st.label) + '</small></div>';
      });
      html += '</div>' + (lg.note ? '<div class="mp-legend-note">' + esc(lg.note) + '</div>' : '') + '</div>';
    });
    div.innerHTML = html;
    div.style.display = html ? '' : 'none';
  }

  var radarBox = L.control({ position: 'bottomleft' });
  radarBox.onAdd = function () {
    var div = L.DomUtil.create('div', 'mp-radar-loops');
    div.style.display = 'none';
    L.DomEvent.disableClickPropagation(div);
    return div;
  };
  radarBox.addTo(map);
  function drawRadarBadges() {
    var div = radarBox.getContainer();
    var html = '';
    Object.keys(radarBadges).forEach(function (id) {
      var b = radarBadges[id];
      if (!b) return;
      var when = b.time ? new Date(b.time * 1000).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }) : '';
      var step = b.count > 1 ? (' · ' + (b.index + 1) + '/' + b.count) : '';
      html += '<div class="mp-radar-loop">Radar ' + esc(when) + step + '</div>';
    });
    div.innerHTML = html;
    div.style.display = html ? '' : 'none';
  }
  function hideRadarBadge(id) {
    if (!radarBadges[id]) return;
    delete radarBadges[id];
    drawRadarBadges();
  }

  // Panes keep a fixed drawing order: base < weather tiles < map overlays < polygons < points.
  function pane(name, z) { map.createPane(name); map.getPane(name).style.zIndex = z; return name; }
  pane('topoShade', 220);
  pane('tilesWeather', 250);
  pane('topoContours', 280);
  pane('tilesRef', 300);
  pane('polys', 410);
  pane('points', 450);
  // All data shapes share ONE canvas. A canvas covers the whole map and takes every tap
  // that lands on it, so a second canvas stacked above (for points, or for your location)
  // would swallow taps meant for the shapes below it. Points are kept drawn above areas
  // with keepPointsOnTop(). The tolerance makes small circles easy to hit with a finger.
  var dataRenderer = L.canvas({ pane: 'points', padding: 0.5, tolerance: 10 });
  var polyRenderer = dataRenderer;
  var pointRenderer = dataRenderer;
  function keepPointsOnTop() {
    Object.keys(layers).forEach(function (id) {
      var lyr = layers[id];
      if (lyr._mpKind !== 'geojson') return;
      lyr.eachLayer(function (l) { if (l instanceof L.CircleMarker) l.bringToFront(); });
    });
    if (here) here.marker.bringToFront();
  }

  var base = null;
  var layers = {};          // id -> Leaflet layer
  var pendingRadar = {};    // id -> radar loop group waiting for tiles after a refresh
  var here = null;          // your position: { marker, circle }

  function dropPendingRadar(id) {
    var pending = pendingRadar[id];
    if (!pending) return;
    pending._mpCancelled = true;
    if (pending._mpStop) pending._mpStop();
    map.removeLayer(pending);
    delete pendingRadar[id];
  }

  // ---------- helpers ----------
  function esc(v) {
    if (v === null || v === undefined) return '';
    return String(v).replace(/[&<>"']/g, function (c) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
    });
  }
  function decodeB64Json(b64) {
    var bin = atob(b64);
    var bytes = new Uint8Array(bin.length);
    for (var i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
    return JSON.parse(new TextDecoder('utf-8').decode(bytes));
  }
  function fmtDate(v) {
    if (v === null || v === undefined || v === '') return '';
    var d = typeof v === 'number' ? new Date(v < 1e12 ? v * 1000 : v) : new Date(v);
    return isNaN(d.getTime()) ? String(v) : d.toLocaleString();
  }
  function ago(unixSeconds) {
    if (!unixSeconds) return '';
    var s = Math.max(0, Date.now() / 1000 - unixSeconds);
    if (s < 90) return Math.round(s) + ' s ago';
    if (s < 5400) return Math.round(s / 60) + ' min ago';
    if (s < 172800) return Math.round(s / 3600) + ' h ago';
    return Math.round(s / 86400) + ' days ago';
  }
  function pick(p, names) {
    for (var i = 0; i < names.length; i++) {
      var v = p[names[i]];
      if (v !== null && v !== undefined && v !== '') return v;
    }
    return null;
  }
  function isNum(v) { return typeof v === 'number' && isFinite(v); }
  function compass(deg) {
    if (!isNum(deg)) return '';
    return ['N', 'NE', 'E', 'SE', 'S', 'SW', 'W', 'NW'][Math.round(deg / 45) % 8];
  }
  // Matches the "Station temperature" key in layers.json.
  function tempColor(t) {
    if (!isNum(t)) return '#9E9E9E';
    if (t < 0) return '#6A3D9A';
    if (t < 20) return '#1F78B4';
    if (t < 32) return '#A6CEE3';
    if (t < 50) return '#B2DF8A';
    if (t < 70) return '#FFFF99';
    if (t < 85) return '#FDBF6F';
    if (t < 95) return '#FF7F00';
    return '#E31A1C';
  }
  function rows(pairs) {
    var html = '<table>';
    pairs.forEach(function (kv) {
      if (kv[1] === null || kv[1] === undefined || kv[1] === '') return;
      html += '<tr><td class="k">' + esc(kv[0]) + '</td><td>' + esc(kv[1]) + '</td></tr>';
    });
    return html + '</table>';
  }
  function genericPopup(p) {
    var pairs = [];
    Object.keys(p || {}).slice(0, 12).forEach(function (k) {
      var v = p[k];
      if (v !== null && typeof v !== 'object') pairs.push([k, v]);
    });
    return rows(pairs);
  }

  // ---------- styles ----------
  var NWS_COLORS = {
    'Tornado Warning': '#FF0000', 'Tornado Watch': '#FFFF00', 'Tornado Emergency': '#8B0000',
    'Severe Thunderstorm Warning': '#FFA500', 'Severe Thunderstorm Watch': '#DB7093',
    'Flash Flood Warning': '#8B0000', 'Flash Flood Watch': '#2E8B57', 'Flood Warning': '#00FF00',
    'Flood Watch': '#2E8B57', 'Flood Advisory': '#00FF7F', 'Special Weather Statement': '#FFE4B5',
    'Winter Storm Warning': '#FF69B4', 'Winter Storm Watch': '#4682B4', 'Blizzard Warning': '#FF4500',
    'Winter Weather Advisory': '#7B68EE', 'Ice Storm Warning': '#8B008B', 'Lake Effect Snow Warning': '#008B8B',
    'High Wind Warning': '#DAA520', 'High Wind Watch': '#B8860B', 'Wind Advisory': '#D2B48C',
    'Red Flag Warning': '#FF1493', 'Fire Weather Watch': '#FFDEAD', 'Excessive Heat Warning': '#C71585',
    'Extreme Heat Warning': '#C71585', 'Heat Advisory': '#FF7F50', 'Dense Fog Advisory': '#708090',
    'Freeze Warning': '#483D8B', 'Frost Advisory': '#6495ED', 'Extreme Cold Warning': '#0000FF',
    'Cold Weather Advisory': '#AFEEEE', 'Hurricane Warning': '#DC143C', 'Hurricane Watch': '#FF00FF',
    'Tropical Storm Warning': '#B22222', 'Tropical Storm Watch': '#F08080', 'Storm Surge Warning': '#B524F7',
    'Special Marine Warning': '#FFA500', 'Gale Warning': '#DDA0DD', 'Small Craft Advisory': '#D8BFD8',
    'Dust Storm Warning': '#FFE4C4', 'Air Quality Alert': '#808080'
  };
  var SEVERITY_COLORS = { Extreme: '#B00020', Severe: '#FF6D00', Moderate: '#FFC400', Minor: '#64B5F6' };

  function nwsColor(p) { return NWS_COLORS[p.event] || SEVERITY_COLORS[p.severity] || '#9E9E9E'; }

  var STYLES = {
    nwsAlerts: {
      style: function (f) {
        var c = nwsColor(f.properties || {});
        return { color: c, weight: 2, fillColor: c, fillOpacity: 0.18, renderer: polyRenderer, pane: 'polys' };
      },
      popup: function (p) {
        return '<h3>' + esc(p.event) + '</h3>' +
          rows([['Severity', p.severity], ['Urgency', p.urgency], ['Area', p.areaDesc],
                ['From', fmtDate(p.effective)], ['Until', fmtDate(p.ends || p.expires)], ['Issued by', p.senderName]]) +
          (p.headline ? '<div class="desc">' + esc(p.headline) + (p.description ? '\n\n' + esc(p.description) : '') + '</div>' : '');
      }
    },
    spcOutlook: {
      style: function (f) {
        var p = f.properties || {};
        return { color: p.stroke || '#555', weight: 1.5, fillColor: p.fill || '#999', fillOpacity: 0.3,
                 renderer: polyRenderer, pane: 'polys' };
      },
      popup: function (p) {
        return '<h3>Severe storm outlook</h3>' +
          rows([['Risk', p.LABEL2 || p.LABEL], ['Valid', p.VALID], ['Expires', p.EXPIRE], ['Issued', p.ISSUE]]);
      }
    },
    firePerimeter: {
      style: function () {
        return { color: '#D7301F', weight: 2, fillColor: '#FC8D59', fillOpacity: 0.2, renderer: polyRenderer, pane: 'polys' };
      },
      popup: function (p) {
        return '<h3>' + esc(pick(p, ['poly_IncidentName', 'attr_IncidentName', 'IncidentName']) || 'Fire perimeter') + '</h3>' +
          rows([['Acres', pick(p, ['poly_GISAcres', 'attr_IncidentSize', 'GISAcres'])],
                ['Contained', (function (v) { return v === null ? null : v + '%'; })(pick(p, ['attr_PercentContained', 'PercentContained']))],
                ['Updated', fmtDate(pick(p, ['poly_DateCurrent', 'attr_ModifiedOnDateTime_dt', 'poly_PolygonDateTime']))]]);
      }
    },
    fireIncident: {
      point: function (f, latlng) {
        var p = f.properties || {};
        var acres = Number(pick(p, ['IncidentSize', 'DailyAcres', 'CalculatedAcres'])) || 0;
        var r = Math.max(4, Math.min(16, 4 + Math.log10(acres + 1) * 2.5));
        var rx = String(p.IncidentTypeCategory || '').toUpperCase() === 'RX';
        return L.circleMarker(latlng, {
          radius: r, color: rx ? '#6D4C41' : '#7A2E00', weight: 1.5,
          fillColor: rx ? '#BCAAA4' : '#FF6A00', fillOpacity: 0.9, renderer: pointRenderer, pane: 'points'
        });
      },
      popup: function (p) {
        var pc = pick(p, ['PercentContained']);
        return '<h3>' + esc(pick(p, ['IncidentName']) || 'Fire') + '</h3>' +
          rows([['Acres', pick(p, ['IncidentSize', 'DailyAcres', 'CalculatedAcres'])],
                ['Contained', pc === null ? null : pc + '%'],
                ['Type', p.IncidentTypeCategory], ['Cause', p.FireCause],
                ['Discovered', fmtDate(p.FireDiscoveryDateTime)], ['Updated', fmtDate(p.ModifiedOnDateTime_dt || p.ModifiedOnDateTime)],
                ['State', p.POOState]]);
      }
    },
    hotspot: {
      point: function (f, latlng) {
        var p = f.properties || {};
        var hours = Number(pick(p, ['hours_old'])) || 0;
        var c = hours <= 6 ? '#FF1F00' : hours <= 24 ? '#FF8A00' : '#FFD000';
        return L.circleMarker(latlng, { radius: 3.5, stroke: false, fillColor: c, fillOpacity: 0.85,
                                        renderer: pointRenderer, pane: 'points' });
      },
      popup: function (p) {
        return '<h3>Satellite heat spot</h3>' +
          rows([['Detected', fmtDate(pick(p, ['esritimeutc', 'acq_date']))], ['Hours old', p.hours_old],
                ['Fire power (MW)', p.frp], ['Confidence', p.confidence], ['Satellite', p.satellite]]);
      }
    },
    earthquake: {
      point: function (f, latlng) {
        var p = f.properties || {};
        var mag = isNum(p.mag) ? p.mag : 3.5;
        var hours = isNum(p.time) ? (Date.now() - p.time) / 3600000 : 999;
        var c = hours <= 1 ? '#D50000' : hours <= 24 ? '#FF6D00' : '#FFD600';
        return L.circleMarker(latlng, {
          radius: Math.max(4, Math.min(26, 3 + (mag - 3) * 3.2)), color: '#3E2723', weight: 1,
          fillColor: c, fillOpacity: 0.75, renderer: pointRenderer, pane: 'points'
        });
      },
      popup: function (p, f) {
        var depth = f && f.geometry && f.geometry.coordinates && f.geometry.coordinates[2];
        return '<h3>' + esc(isNum(p.mag) ? 'M ' + p.mag.toFixed(1) : 'Earthquake') + '</h3>' +
          rows([['Where', p.place],
                ['When', isNum(p.time) ? fmtDate(p.time) + ' (' + ago(p.time / 1000) + ')' : null],
                ['Depth', isNum(depth) ? Math.round(depth) + ' km (' + Math.round(depth * 0.621371) + ' mi)' : null],
                ['Felt reports', isNum(p.felt) && p.felt > 0 ? p.felt : null],
                ['Alert level', p.alert],
                ['Tsunami', p.tsunami === 1 ? 'Possible, check official warnings' : null],
                ['Status', p.status]]) +
          (typeof p.url === 'string' && p.url.indexOf('https://earthquake.usgs.gov/') === 0
            ? '<p><a href="' + esc(p.url) + '" target="_blank" rel="noopener">USGS event page</a></p>' : '');
      }
    },
    stations: {
      point: function (f, latlng) {
        var p = f.properties || {};
        var c = tempColor(p.tmpf);
        var m = L.circleMarker(latlng, {
          radius: 6, color: '#263238', weight: 1, fillColor: c, fillOpacity: 0.95,
          renderer: pointRenderer, pane: 'points'
        });
        if (map.getZoom() >= 7 && isNum(p.tmpf)) {
          m.bindTooltip(Math.round(p.tmpf) + '°' + (isNum(p.pday) && p.pday > 0 ? ' · ' + p.pday.toFixed(2) + '"' : ''),
            { permanent: true, direction: 'right', offset: [6, 0], className: 'stn-label' });
        }
        return m;
      },
      popup: function (p) {
        var wind = null;
        if (isNum(p.sknt)) {
          wind = p.sknt === 0 ? 'Calm' : (compass(p.drct) + ' ' + Math.round(p.sknt * 1.15078) + ' mph' +
            (isNum(p.gust) && p.gust > 0 ? ', gusts ' + Math.round(p.gust * 1.15078) + ' mph' : ''));
        }
        return '<h3>' + esc(p.name || p.station) + '</h3>' +
          rows([['Station', p.station + (p.network ? ' (' + p.network + ')' : '')],
                ['Observed', fmtDate(p.utc_valid)],
                ['Temperature', isNum(p.tmpf) ? Math.round(p.tmpf) + ' °F' : null],
                ['Feels like', isNum(p.feel) && Math.round(p.feel) !== Math.round(p.tmpf) ? Math.round(p.feel) + ' °F' : null],
                ['Dew point', isNum(p.dwpf) ? Math.round(p.dwpf) + ' °F' : null],
                ['Humidity', isNum(p.relh) ? Math.round(p.relh) + '%' : null],
                ['Wind', wind],
                ['Rain today', isNum(p.pday) ? p.pday.toFixed(2) + ' in' : null],
                ['Rain last hour', isNum(p.phour) && p.phour > 0 ? p.phour.toFixed(2) + ' in' : null],
                ['High / low today', isNum(p.max_tmpf) && isNum(p.min_tmpf) ? Math.round(p.max_tmpf) + ' / ' + Math.round(p.min_tmpf) + ' °F' : null],
                ['Snow today', isNum(p.snow) && p.snow > 0 ? p.snow + ' in' : null],
                ['Snow depth', isNum(p.snowd) && p.snowd > 0 ? p.snowd + ' in' : null],
                ['Visibility', isNum(p.vsby) ? p.vsby + ' mi' : null],
                ['Elevation', isNum(p.elev_ft) ? p.elev_ft + ' ft' : null],
                ['Pressure', isNum(p.alti) ? p.alti.toFixed(2) + ' inHg' : null],
                ['Weather', p.wxcodes],
                ['Road surface', isNum(p.tsf0) ? Math.round(p.tsf0) + ' °F' : null]]);
      }
    },
    meshtastic: {
      point: function (f, latlng) {
        var p = f.properties || {};
        var ageH = p.lastSeen ? (Date.now() / 1000 - p.lastSeen) / 3600 : 24;
        var op = Math.max(0.35, 1 - ageH / 24);
        var router = /ROUTER|REPEATER/.test(String(p.role || ''));
        var m = L.circleMarker(latlng, {
          radius: router ? 7 : 5.5, color: router ? '#0D47A1' : '#1B5E20', weight: 1.5,
          fillColor: router ? '#4FC3F7' : '#67EA94', fillOpacity: op, opacity: op,
          renderer: pointRenderer, pane: 'points'
        });
        if (p.shortName) m.bindTooltip(esc(p.shortName), { permanent: false, direction: 'top', className: 'mesh-label' });
        return m;
      },
      popup: function (p) {
        return '<h3>' + esc(p.longName || p.shortName || p.id) + '</h3>' +
          rows([['Short name', p.shortName], ['Node', p.id], ['Hardware', p.hwModel], ['Role', p.role],
                ['Last heard', ago(p.lastSeen)], ['Battery', p.batteryLevel ? (p.batteryLevel > 100 ? 'Powered' : p.batteryLevel + '%') : null],
                ['Altitude', p.altitude ? p.altitude + ' m' : null],
                ['Temperature', p.temperature ? p.temperature + ' °C' : null],
                ['Humidity', p.relativeHumidity ? p.relativeHumidity + '%' : null],
                ['Pressure', p.barometricPressure ? p.barometricPressure + ' hPa' : null],
                ['Region', p.region], ['Preset', p.modemPreset], ['Firmware', p.fwVersion],
                ['Neighbors', p.neighborCount || null]]);
      }
    }
  };

  // ---------- public API used by the .NET app ----------
  var api = {
    ready: false,

    setBase: function (def) {
      if (base) { map.removeLayer(base); base = null; }
      base = L.tileLayer(def.url, {
        attribution: def.attribution || '',
        subdomains: def.subdomains || 'abc',
        maxNativeZoom: def.maxNativeZoom || 19,
        maxZoom: 20
      }).addTo(map);
      base.bringToBack();
      return 'ok';
    },

    // Adds a raster overlay, or points an existing one at a new URL (used to refresh radar).
    setTile: function (def) {
      var existing = layers[def.id];
      if (existing && existing.setUrl && existing._mpKind === 'tile') {
        existing.setUrl(def.url, false);
        existing.setOpacity(def.opacity == null ? 1 : def.opacity);
        return 'updated';
      }
      api.remove(def.id);
      var isRef = def.group === 'Map overlays';
      var layer = L.tileLayer(def.url, {
        attribution: def.attribution || '',
        subdomains: def.subdomains || 'abc',
        opacity: def.opacity == null ? 1 : def.opacity,
        maxNativeZoom: def.maxNativeZoom || 18,
        maxZoom: 20,
        zIndex: def.zIndex || 1,
        pane: isRef ? 'tilesRef' : 'tilesWeather'
      });
      layer._mpKind = 'tile';
      layers[def.id] = layer.addTo(map);
      return 'added';
    },

    // Animated radar: keep every frame loaded and cycle opacity so tiles are not
    // re-fetched each loop and the overlay does not flash empty between frames.
    setRadarLoop: function (def) {
      var frames = def.frames || [];
      if (!frames.length) {
        api.remove(def.id);
        return 'empty';
      }

      dropPendingRadar(def.id);
      var old = layers[def.id];
      var opacity = def.opacity == null ? 0.7 : def.opacity;
      var frameMs = def.frameMs || 550;
      var holdNewest = def.holdNewestTicks == null ? 2 : def.holdNewestTicks;
      var group = L.layerGroup();
      group._mpKind = 'radarloop';
      var tiles = [];
      frames.forEach(function (f, i) {
        var lyr = L.tileLayer(f.url, {
          attribution: i === 0 ? (def.attribution || '') : '',
          opacity: 0,
          maxNativeZoom: def.maxNativeZoom || 12,
          maxZoom: 20,
          zIndex: (def.zIndex || 1) + i,
          pane: 'tilesWeather',
          updateWhenIdle: false,
          keepBuffer: 2
        });
        tiles.push(lyr);
        group.addLayer(lyr);
      });

      var idx = frames.length - 1;
      var held = 0;
      var timer = null;
      var swapped = false;

      function show(i) {
        tiles.forEach(function (t, j) { t.setOpacity(j === i ? opacity : 0); });
        idx = i;
        radarBadges[def.id] = { time: frames[i].time, index: i, count: frames.length };
        drawRadarBadges();
      }

      function tick() {
        if (frames.length <= 1) return;
        if (idx >= frames.length - 1) {
          if (held < holdNewest) { held++; return; }
          held = 0;
          show(0);
          return;
        }
        show(idx + 1);
      }

      function start() {
        if (timer || frames.length <= 1) return;
        timer = setInterval(tick, frameMs);
      }

      function swapIn() {
        if (swapped || group._mpCancelled) return;
        swapped = true;
        if (pendingRadar[def.id] === group) delete pendingRadar[def.id];
        if (old) {
          if (old._mpStop) old._mpStop();
          map.removeLayer(old);
        }
        show(frames.length - 1);
        group.addTo(map);
        layers[def.id] = group;
        start();
      }

      group._mpStop = function () {
        group._mpCancelled = true;
        if (timer) { clearInterval(timer); timer = null; }
        // A refresh can cancel a pending group while the previous loop is still on screen.
        if (!layers[def.id] || layers[def.id] === group) hideRadarBadge(def.id);
      };

      // First load can appear immediately; a refresh waits until the newest frame
      // has tiles so the previous loop stays on screen instead of flashing blank.
      if (!old) {
        swapIn();
      } else {
        pendingRadar[def.id] = group;
        var newest = tiles[tiles.length - 1];
        newest.once('load', swapIn);
        setTimeout(swapIn, 4000);
        group.addTo(map);
        tiles.forEach(function (t) { t.setOpacity(0); });
      }
      return String(frames.length);
    },

    setTopography: function (def) {
      api.remove(def.id);
      var group = L.layerGroup();
      group._mpKind = 'topography';
      var bounds = [[def.south, def.west], [def.north, def.east]];
      if (def.hillshadePngBase64) {
        var shade = L.imageOverlay('data:image/png;base64,' + def.hillshadePngBase64, bounds, {
          opacity: def.opacity == null ? 0.62 : def.opacity,
          pane: 'topoShade',
          interactive: false,
          attribution: def.attribution || ''
        });
        group.addLayer(shade);
      }
      var geo = def.contoursGeoJsonBase64 ? decodeB64Json(def.contoursGeoJsonBase64) : { features: [] };
      var contours = L.geoJSON(geo, {
        pane: 'topoContours',
        interactive: false,
        style: function (f) {
          var index = f.properties && f.properties.index;
          return {
            color: index ? '#3E2723' : '#5D4037',
            weight: index ? 2.2 : 1,
            opacity: index ? 0.92 : 0.7,
            pane: 'topoContours'
          };
        },
        onEachFeature: function (f, layer) {
          var p = f.properties || {};
          if (!p.index || !p.label || !layer.getLatLngs) return;
          var latlngs = layer.getLatLngs();
          if (!latlngs || latlngs.length < 8) return;
          var mid = latlngs[Math.floor(latlngs.length / 2)];
          var pt = map.latLngToContainerPoint(mid);
          var crowded = false;
          group.eachLayer(function (other) {
            if (crowded || !other._mpTopoLabel) return;
            if (map.latLngToContainerPoint(other.getLatLng()).distanceTo(pt) < 56) crowded = true;
          });
          if (crowded) return;
          var label = L.marker(mid, {
            pane: 'topoContours',
            interactive: false,
            icon: L.divIcon({ className: 'topo-label', html: esc(p.label), iconSize: [36, 14], iconAnchor: [18, 7] })
          });
          label._mpTopoLabel = true;
          group.addLayer(label);
        }
      });
      group.addLayer(contours);
      group.addTo(map);
      layers[def.id] = group;

      var minFt = def.minFt, maxFt = def.maxFt;
      legends[def.id] = {
        title: 'Elevation (feet)',
        stops: [
          { label: String(minFt), color: '#C8E6C9' },
          { label: String(Math.round((minFt + maxFt) / 2)), color: '#FFF59D' },
          { label: String(maxFt), color: '#BCAAA4' }
        ],
        note: 'Contours every ' + def.intervalFt + ' ft. Index lines every ' + def.indexIntervalFt + ' ft are labeled.'
      };
      drawLegends();
      return String(geo.features ? geo.features.length : 0);
    },

    setGeoJson: function (id, b64, styleName, attribution) {
      var data = decodeB64Json(b64);
      var s = STYLES[styleName] || {};
      var old = layers[id];
      var layer = L.geoJSON(data, {
        style: s.style || function () { return { color: '#3388ff', weight: 2, renderer: polyRenderer, pane: 'polys' }; },
        pointToLayer: s.point || function (f, latlng) {
          return L.circleMarker(latlng, { radius: 5, renderer: pointRenderer, pane: 'points' });
        },
        onEachFeature: function (f, l) {
          var p = f.properties || {};
          l._mpPopup = function () { return (s.popup || genericPopup)(p, f); };
        },
        attribution: attribution || '',
        renderer: polyRenderer,
        pane: 'polys'
      });
      layer._mpKind = 'geojson';
      // Leaflet's own canvas tap handling is off for data shapes; see "Taps".
      layer.eachLayer(function (l) { l.options.interactive = false; });
      layer.addTo(map);
      if (old) map.removeLayer(old);    // swap after the new data is on screen, so nothing flickers
      layers[id] = layer;
      var hasAreas = false;
      layer.eachLayer(function (l) { if (!(l instanceof L.CircleMarker)) hasAreas = true; });
      if (hasAreas) keepPointsOnTop();
      return String(data.features ? data.features.length : 0);
    },

    remove: function (id) {
      dropPendingRadar(id);
      if (layers[id]) {
        if (layers[id]._mpStop) layers[id]._mpStop();
        map.removeLayer(layers[id]);
        delete layers[id];
      }
      hideRadarBadge(id);
      if (legends[id]) { delete legends[id]; drawLegends(); }
      return 'ok';
    },

    setLegend: function (id, legend) {
      legends[id] = legend;
      drawLegends();
      return 'ok';
    },

    setLocation: function (lat, lon, accuracy, center) {
      var ll = [lat, lon];
      if (!here) {
        here = {
          circle: L.circle(ll, { radius: accuracy || 0, color: '#1E88E5', weight: 1, fillOpacity: 0.12, interactive: false }).addTo(map),
          marker: L.circleMarker(ll, { radius: 7, color: '#FFFFFF', weight: 2.5, fillColor: '#1E88E5', fillOpacity: 1,
                                       interactive: false, renderer: dataRenderer, pane: 'points' }).addTo(map)
        };
        here.marker._mpPopup = function () { return '<h3>You are here</h3>'; };
      } else {
        here.circle.setLatLng(ll).setRadius(accuracy || 0);
        here.marker.setLatLng(ll);
      }
      if (center) map.setView(ll, Math.max(map.getZoom(), 9));
      return 'ok';
    },

    setView: function (lat, lon, zoom) { map.setView([lat, lon], zoom); return 'ok'; },

    // "west,south,east,north,zoom", clamped to the real world so data queries stay valid.
    getView: function () {
      var b = map.getBounds();
      var w = b.getWest(), e = b.getEast();
      if (e - w >= 360) { w = -180; e = 180; }
      else {
        w = ((w + 540) % 360) - 180;
        e = ((e + 540) % 360) - 180;
        if (e < w) { w = -180; e = 180; }   // view crosses the dateline: ask for everything
      }
      var s = Math.max(-85, b.getSouth()), n = Math.min(85, b.getNorth());
      var c = map.getCenter();
      return [w.toFixed(4), s.toFixed(4), e.toFixed(4), n.toFixed(4), map.getZoom(),
              c.lat.toFixed(5), c.lng.toFixed(5)].join(',');
    }
  };

  // ---------- Taps ----------
  // Popups open from our own tap handling instead of Leaflet's click events on the canvas.
  // On phones those clicks were not reaching the shapes, so tapping a circle did nothing.
  // A tap is a short press that barely moves; pans, pinches and long presses are ignored.
  var TAP_SLOP = 14;   // extra pixels around a circle that still count as a hit

  function hitTest(containerPoint) {
    var lp = map.containerPointToLayerPoint(containerPoint);
    var best = null, bestDist = Infinity, area = null;
    function check(l) {
      if (l instanceof L.LayerGroup) {   // a feature made of several shapes
        l.eachLayer(function (c) { if (!c._mpPopup) c._mpPopup = l._mpPopup; check(c); });
        return;
      }
      if (l instanceof L.CircleMarker) {
        if (!l._point) return;
        var d = l._point.distanceTo(lp);
        if (d <= (l._radius || 0) + TAP_SLOP && d < bestDist) { best = l; bestDist = d; }
      } else if (!best && l._containsPoint && l._pxBounds) {
        try { if (l._containsPoint(lp)) area = l; } catch (err) { /* shape not drawn yet */ }
      }
    }
    Object.keys(layers).forEach(function (id) {
      var lyr = layers[id];
      if (lyr._mpKind === 'geojson') lyr.eachLayer(check);
    });
    if (here) check(here.marker);
    return best || area;
  }

  function popupHtml(l) {
    try { return l._mpPopup ? l._mpPopup() : null; }
    catch (err) { return '<h3>Details</h3><p>' + esc(err && err.message) + '</p>'; }
  }

  function handleTap(containerPoint) {
    var hit = hitTest(containerPoint);
    if (!hit) { map.closePopup(); return; }
    var html = popupHtml(hit);
    if (!html) { map.closePopup(); return; }
    var at = hit instanceof L.CircleMarker ? hit.getLatLng() : map.containerPointToLatLng(containerPoint);
    L.popup({ maxWidth: 280, autoPanPadding: [16, 70] }).setLatLng(at).setContent(html).openOn(map);
  }

  (function wireTaps() {
    var box = map.getContainer();
    var start = null;
    function ignore(target) {
      return target && target.closest && target.closest('.leaflet-control-container, .leaflet-popup');
    }
    function down(x, y, target) { start = ignore(target) ? null : { x: x, y: y, t: Date.now() }; }
    function up(x, y) {
      var s0 = start; start = null;
      if (!s0) return;
      if (Math.abs(x - s0.x) + Math.abs(y - s0.y) > 12 || Date.now() - s0.t > 700) return;
      handleTap(map.mouseEventToContainerPoint({ clientX: x, clientY: y }));
    }
    if (window.PointerEvent) {
      box.addEventListener('pointerdown', function (e) {
        if (!e.isPrimary) { start = null; return; }   // second finger: a pinch, not a tap
        down(e.clientX, e.clientY, e.target);
      }, true);
      box.addEventListener('pointerup', function (e) { if (e.isPrimary) up(e.clientX, e.clientY); }, true);
      box.addEventListener('pointercancel', function () { start = null; }, true);
    } else {
      box.addEventListener('touchstart', function (e) {
        if (e.touches.length !== 1) { start = null; return; }
        down(e.touches[0].clientX, e.touches[0].clientY, e.target);
      }, true);
      box.addEventListener('touchend', function (e) {
        var t = e.changedTouches && e.changedTouches[0];
        if (t) up(t.clientX, t.clientY);
      }, true);
      box.addEventListener('mousedown', function (e) { down(e.clientX, e.clientY, e.target); }, true);
      box.addEventListener('mouseup', function (e) { up(e.clientX, e.clientY); }, true);
    }
  })();

  window.MapPoly = api;
  api.ready = true;
})();
