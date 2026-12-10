"""Builds the plugin's built-in catalogue from the Wrestling Chronology app's library packs.

Usage: python3 tools/build_catalogue.py <APK assets folder>
(the folder containing libraries/ and sources/ from the app's APK). Writes Jellyfin.Plugin.WrestlingFinder/Catalogue/*.json.gz:
  <promotion>.json.gz  the dated shows and their video links
  sources.json.gz      the app's source list (Internet Archive collections, official YouTube playlists),
                       used by the plugin's "Scan for new videos" button
"""
import gzip, json, os, sys

assets = sys.argv[1]
src = os.path.join(assets, 'libraries')
out = os.path.join(os.path.dirname(__file__), '..', 'Jellyfin.Plugin.WrestlingFinder', 'Catalogue')
os.makedirs(out, exist_ok=True)

for promo in ['wwe', 'wcw', 'ecw', 'tna']:
    with open(os.path.join(src, promo + '.json'), encoding='utf-8') as f:
        pack = json.load(f)
    episodes = []
    for e in pack['episodes']:
        sources = []
        for s in e.get('sources', []):
            t = s.get('type')
            if t == 'archive' and s.get('url'):
                url = s['url']
            elif t == 'youtube' and s.get('videoId'):
                url = 'https://www.youtube.com/watch?v=' + s['videoId']
            elif t == 'dailymotion' and s.get('videoId'):
                url = 'https://www.dailymotion.com/video/' + s['videoId']
            else:
                continue
            parts = len(s.get('videoIds') or []) or 1
            sources.append({k: v for k, v in {
                'type': t, 'url': url, 'label': s.get('label', ''),
                'duration': s.get('duration') or 0, 'height': s.get('height') or 0,
                'parts': parts if parts > 1 else None,
                'official': True if s.get('direct') and t == 'youtube' else None,
            }.items() if v not in (None, '')})
        if not sources:
            continue
        episodes.append({k: v for k, v in {
            'date': e['date'], 'show': e['show'], 'title': e.get('title') or e['show'],
            'duration': e.get('duration') or 0, 'thumb': e.get('thumbnail') or '',
            'sources': sources,
        }.items() if v not in (None, '')})
    with gzip.open(os.path.join(out, promo + '.json.gz'), 'wt', encoding='utf-8', compresslevel=9) as f:
        json.dump({'promotion': promo, 'episodes': episodes}, f, ensure_ascii=False, separators=(',', ':'))
    print(promo, len(episodes), 'episodes,', sum(len(e['sources']) for e in episodes), 'sources')

# The source list: which Internet Archive collections and YouTube playlists to scan for new uploads.
sources = []
for promo in ['wwe', 'wcw', 'ecw', 'tna']:
    with open(os.path.join(assets, 'sources', promo + '.json'), encoding='utf-8') as f:
        cfg = json.load(f)
    arch = cfg.get('archive') or {}
    if arch.get('enabled', True):
        for c in arch.get('collections', []):
            if not c.get('enabled', True):
                continue
            sources.append({k: v for k, v in {
                'kind': 'archive', 'promotion': promo, 'id': c['id'], 'name': c.get('name', ''),
                'show': c.get('showHint') or '', 'order': c.get('dateOrder') or 'MDY', 'year': c.get('year'),
                # files the app already catalogued (skip them when scanning)
                'known': sorted((c.get('overrides') or {}).keys()),
            }.items() if v not in (None, '', [])})
    yt = cfg.get('youtube') or {}
    if yt.get('enabled', True):
        for p in yt.get('playlists', []):
            if p.get('enabled', True):
                sources.append({'kind': 'youtube', 'promotion': promo, 'id': p['id'], 'name': p.get('name', ''),
                                'show': '' if p.get('show') in (None, 'Auto') else p['show'],
                                'limit': 150 if p.get('recentOnly') else 1000})
with gzip.open(os.path.join(out, 'sources.json.gz'), 'wt', encoding='utf-8', compresslevel=9) as f:
    json.dump({'sources': sources}, f, ensure_ascii=False, separators=(',', ':'))
print('sources', len(sources), '(', sum(1 for s in sources if s['kind'] == 'archive'), 'archive,', sum(1 for s in sources if s['kind'] == 'youtube'), 'youtube )')
