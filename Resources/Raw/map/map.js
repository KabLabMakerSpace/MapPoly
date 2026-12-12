// MapPoly map page. The .NET app drives this page through window.MapPoly:
// it tells the page which layers to show and hands it data; the page only draws.
(function () {
  'use strict';

  var map = L.map('map', {
    zoomControl: false,
    worldCopyJump: true,
    preferCanvas: true,
    minZoom: 2
  }).setView([39.5, -98.35], 4);

  L.control.zoom({ position: 'bottomright' }).addTo(map);
  L.control.scale({ position: 'bottomleft' }).addTo(map);
  map.attributionControl.setPrefix('<a href="https://leafletjs.com">Leaflet</a>');

  // Panes keep a fixed drawing order: base < weather tiles < map overlays < polygons < points.
  function pane(name, z) { map.createPane(name); map.getPane(name).style.zIndex = z; return name; }
  pane('tilesWeather', 250);
  pane('tilesRef', 300);
  pane('polys', 410);
  pane('points', 450);
  map.getPane('polys').style.pointerEvents = 'auto';
  var polyRenderer = L.canvas({ pane: 'polys', padding: 0.5, tolerance: 4 });
  var pointRenderer = L.canvas({ pane: 'points', padding: 0.5, tolerance: 6 });

  var base = null;
  var layers = {};          // id -> Leaflet layer
  var here = null;          // your position: { marker, circle }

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
          l.bindPopup(function () { return (s.popup || genericPopup)(p); }, { maxWidth: 280 });
        },
        attribution: attribution || '',
        renderer: polyRenderer,
        pane: 'polys'
      });
      layer._mpKind = 'geojson';
      layer.addTo(map);
      if (old) map.removeLayer(old);    // swap after the new data is on screen, so nothing flickers
      layers[id] = layer;
      return String(data.features ? data.features.length : 0);
    },

    remove: function (id) {
      if (layers[id]) { map.removeLayer(layers[id]); delete layers[id]; }
      return 'ok';
    },

    setLocation: function (lat, lon, accuracy, center) {
      var ll = [lat, lon];
      if (!here) {
        here = {
          circle: L.circle(ll, { radius: accuracy || 0, color: '#1E88E5', weight: 1, fillOpacity: 0.12, interactive: false }).addTo(map),
          marker: L.circleMarker(ll, { radius: 7, color: '#FFFFFF', weight: 2.5, fillColor: '#1E88E5', fillOpacity: 1, pane: 'points' })
            .bindPopup('You are here').addTo(map)
        };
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

  window.MapPoly = api;
  api.ready = true;
})();
