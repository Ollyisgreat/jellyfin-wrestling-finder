"""Builds the plugin's built-in catalogue from the Wrestling Chronology app's library packs.

Usage: python3 tools/build_catalogue.py <folder with wwe.json, wcw.json, ecw.json, tna.json>
(the packs are in the app's APK under assets/libraries/). Writes Jellyfin.Plugin.WrestlingFinder/Catalogue/*.json.gz
"""
import gzip, json, os, sys

src = sys.argv[1]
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
