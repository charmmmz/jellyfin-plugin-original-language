"""Exercise a standalone Jellyfin installation with synthetic video fixtures."""
import argparse
import json
import os
from pathlib import Path
import shutil
import time
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, urlopen
from xml.etree import ElementTree


SAMPLES = {
    '496243': ('Parasite (2019)', '기생충', 'Parasite', '寄生虫', 'ko', '송강호'),
    '670': ('Oldboy (2003)', '올드보이', 'Oldboy', '老男孩', 'ko', '최민식'),
    '346': ('Seven Samurai (1954)', '七人の侍', 'Seven Samurai', '七武士', 'ja', '三船敏郎'),
    '348': ('Alien (1979)', 'Alien', 'Alien', '异形', 'en', 'Sigourney Weaver'),
    '940721': ('Godzilla Minus One (2023)', 'ゴジラ-1.0', 'Godzilla Minus One', '哥斯拉-1.0', 'ja', '神木隆之介'),
}
PROVIDER = 'TMDb (Original Language)'
MEILI_INDEX = 'jellyfin-language-lab'
CLIENT = 'MediaBrowser Client="Jellyfin Language QA", Device="Lab", DeviceId="jellyfin-language-qa", Version="1.0"'


def eventually(read, description, timeout=100):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        result = read()
        if result:
            return result
        time.sleep(1)
    raise RuntimeError(f'Timed out waiting for {description}')


def request(base, path, *, method='GET', params=None, body=None, headers=None):
    if params:
        path += '?' + urlencode(params)
    headers = dict(headers or {})
    if body is not None:
        headers['Content-Type'] = 'application/json'
    try:
        with urlopen(Request(base + path, method=method, headers=headers,
                             data=json.dumps(body, ensure_ascii=False).encode() if body is not None else None),
                     timeout=25) as response:
            payload = response.read()
    except HTTPError as exc:
        raise RuntimeError(f'{method} {path.split("?")[0]} returned HTTP {exc.code}') from None
    return json.loads(payload) if payload else None


class Lab:
    def __init__(self, directory):
        self.directory = directory
        self.state = json.loads((directory / 'local.json').read_text())
        self.admin_token = None

    def jellyfin(self, path, method='GET', *, body=None, params=None, token=None):
        auth = CLIENT
        if token or self.admin_token:
            auth += f', Token="{token or self.admin_token}"'
        return request(self.state['base'], path, method=method, body=body, params=params,
                       headers={'Authorization': auth, 'Accept': 'application/json; profile="PascalCase"'})

    def sign_in(self, username, password):
        data = self.jellyfin('/Users/AuthenticateByName', 'POST', body={'Username': username, 'Pw': password})
        return data['AccessToken'], data['User']['Id']

    def meili(self, path, method='GET', body=None):
        return request('http://127.0.0.1:17700', path, method=method, body=body,
                       headers={'Authorization': 'Bearer ' + self.state['meili_key']})

    def bootstrap(self):
        if not self.jellyfin('/System/Info/Public')['StartupWizardCompleted']:
            self.jellyfin('/Startup/Configuration', 'POST', body={
                'UICulture': 'en-US', 'PreferredMetadataLanguage': 'en', 'MetadataCountryCode': 'US'})
            self.jellyfin('/Startup/User')
            self.jellyfin('/Startup/User', 'POST', body={'Name': 'Lab Admin', 'Password': self.state['admin_password']})
            self.jellyfin('/Startup/RemoteAccess', 'POST', body={
                'EnableRemoteAccess': True, 'EnableAutomaticPortMapping': False})
            self.jellyfin('/Startup/Complete', 'POST')
        self.admin_token, _ = self.sign_in('Lab Admin', self.state['admin_password'])
        system_config = self.jellyfin('/System/Configuration')
        if system_config.get('ServerName') != 'Jellyfin Language Lab':
            self.jellyfin('/System/Configuration', 'POST', body={**system_config, 'ServerName': 'Jellyfin Language Lab'})
        tmdb = self.plugin('TMDb')
        path = f'/Plugins/{tmdb["Id"]}/Configuration'
        config = self.jellyfin(path)
        key = os.environ.get('JELLYFIN_TMDB_API_KEY') or (self.directory / 'tmdb-key').read_text().strip()
        if config.get('TmdbApiKey') != key:
            self.jellyfin(path, 'POST', body={**config, 'TmdbApiKey': key})
        viewer = next((x for x in self.jellyfin('/Users') if x['Name'] == 'Lab Viewer'), None)
        if not viewer:
            viewer = self.jellyfin('/Users/New', 'POST', body={'Name': 'Lab Viewer', 'Password': self.state['viewer_password']})
        assert self.jellyfin('/Users/' + viewer['Id'])['Policy']['IsAdministrator'] is False
        print('Jellyfin lab and read-only viewer configured.')

    def plugin(self, name):
        plugins = self.jellyfin('/Plugins')
        return next(p for p in plugins if p['Name'] == name and p['Status'] == 'Active')

    def fixtures(self, video):
        self.admin_token, admin_id = self.sign_in('Lab Admin', self.state['admin_password'])
        print('Active plugin:', self.plugin('Original Language Metadata')['Version'], flush=True)
        for tmdb, (folder, *_) in SAMPLES.items():
            label = f'{folder} [tmdbid-{tmdb}]'
            directory = self.directory / 'movies' / label
            directory.mkdir(exist_ok=True)
            path = directory / f'{label}.mp4'
            if not path.exists():
                shutil.copyfile(video, path)
        options = {
            'PathInfos': [{'Path': '/movies'}], 'MetadataSavers': ['Nfo'],
            'PreferredMetadataLanguage': 'en', 'MetadataCountryCode': 'US',
            'EnableRealtimeMonitor': False, 'EnableChapterImageExtraction': False,
            'ExtractChapterImagesDuringLibraryScan': False, 'AutomaticallyAddToCollection': False,
            'TypeOptions': [{'Type': 'Movie', 'MetadataFetchers': [PROVIDER], 'ImageFetchers': ['No external artwork']}]
        }
        libraries = self.jellyfin('/Library/VirtualFolders')
        if not any(row['Name'] == 'Movies' for row in libraries):
            self.jellyfin('/Library/VirtualFolders', 'POST', params={'name': 'Movies', 'collectionType': 'movies', 'refreshLibrary': 'true'},
                          body={'LibraryOptions': options})
        else:
            self.jellyfin('/Library/Refresh', 'POST')

        def movies():
            rows = self.jellyfin('/Items', params={'userId': admin_id, 'includeItemTypes': 'Movie', 'recursive': 'true', 'fields': 'ProviderIds'})['Items']
            matched = {(row.get('ProviderIds') or {}).get('Tmdb'): row['Name'] for row in rows}
            if matched == {tmdb_id: sample[1] for tmdb_id, sample in SAMPLES.items()}:
                return rows

        rows = eventually(movies, 'the first localized library scan', timeout=150)
        eventually(lambda: next(t for t in self.jellyfin('/ScheduledTasks') if t['Key'] == 'RefreshLibrary')['State'] == 'Idle',
                   'the library scan to finish')
        for row in rows:
            print('Imported', row['Name'], row['ProviderIds']['Tmdb'])

    def verify_metadata(self):
        self.admin_token, admin_id = self.sign_in('Lab Admin', self.state['admin_password'])
        movies = self.jellyfin('/Items', params={
            'userId': admin_id, 'includeItemTypes': 'Movie', 'recursive': 'true', 'fields': 'ProviderIds,Path'})['Items']
        result = []
        assert len(movies) == len(SAMPLES)
        for row in movies:
            item = self.jellyfin(f'/Items/{row["Id"]}', params={'userId': admin_id})
            tmdb_id = item['ProviderIds']['Tmdb']
            _, title, _, _, language, actor = SAMPLES[tmdb_id]
            relative = Path(row['Path']).relative_to('/movies')
            nfo = self.directory / 'movies' / relative.parent / 'movie.nfo'
            doc = ElementTree.parse(nfo).getroot()
            people = [person['Name'] for person in item.get('People', []) if person['Type'] == 'Actor']
            tags = [x.text for x in doc.findall('actor/name')]
            plot = doc.findtext('plot') or ''
            overview = item.get('Overview') or ''
            result.append({'id': item['Id'], 'tmdb': tmdb_id, 'page_title': item['Name'], 'nfo_title': doc.findtext('title'),
                           'original_title': doc.findtext('originaltitle'), 'nfo_language': doc.findtext('originallanguage'),
                           'overview_matches': overview == plot and bool(plot), 'plot_sample': plot[:55],
                           'actor': actor, 'actor_in_page': actor in people, 'actor_in_nfo': actor in tags,
                           'nfo_collection_id': doc.findtext('collectionnumber'),
                           'nfo_actor_count': len(tags), 'expected_title': title, 'expected_language': language})
        print(json.dumps(result, ensure_ascii=False, indent=2), flush=True)
        (self.directory / 'metadata-result.json').write_text(json.dumps(result, ensure_ascii=False, indent=2))
        assert all(one['page_title'] == one['nfo_title'] == one['expected_title'] == one['original_title']
                   and one['nfo_language'] == one['expected_language'] and one['overview_matches'] and one['actor_in_page']
                   and one['actor_in_nfo'] for one in result), 'Metadata or NFO verification differs from expected'
        assert next(row for row in result if row['tmdb'] == '348')['nfo_collection_id'] == '8091'

    def configure_search(self):
        self.admin_token, _ = self.sign_in('Lab Admin', self.state['admin_password'])
        plugin = self.plugin('Meilisearch')
        path = f'/Plugins/{plugin["Id"]}/Configuration'
        config = self.jellyfin(path)
        print('Meilisearch configuration fields:', list(config), flush=True)
        updates = {'Url': 'http://meilisearch:7700', 'ApiKey': self.state['meili_key'], 'IndexName': MEILI_INDEX}
        assert all(key in config for key in updates), 'Unexpected plugin configuration schema'
        self.jellyfin(path, 'POST', body={**config, **updates})
        tasks = self.jellyfin('/ScheduledTasks')
        task = next(t for t in tasks if 'meilisearch' in (t.get('Name') or '').lower() and
                    any(k in t['Name'].lower() for k in ('rebuild', 'update')))
        self.jellyfin(f'/ScheduledTasks/Running/{task["Id"]}', 'POST')

        def indexed():
            try:
                return self.meili(f'/indexes/{MEILI_INDEX}/stats')['numberOfDocuments'] >= len(SAMPLES)
            except RuntimeError:
                return False

        eventually(indexed, 'Meilisearch to index the pilot library')
        print('Meilisearch index populated.')

    def set_aliases(self):
        synonyms = {}
        for _, canonical, english, chinese, _, _ in SAMPLES.values():
            for alias in dict.fromkeys((canonical, english, chinese)):
                if alias.casefold() != canonical.casefold():
                    synonyms[alias] = [canonical]
        response = self.meili(f'/indexes/{MEILI_INDEX}/settings/synonyms', 'PUT', body=synonyms)
        task_id = response['taskUid']
        eventually(lambda: self.meili(f'/tasks/{task_id}')['status'] in ('succeeded', 'failed'), 'the search aliases')
        assert self.meili(f'/tasks/{task_id}')['status'] == 'succeeded'

    def verify_search(self):
        token, user = self.sign_in('Lab Viewer', self.state['viewer_password'])
        entries = []
        for tmdb, (_, native, english, chinese, _, _) in SAMPLES.items():
            ids = set()
            for query in dict.fromkeys((native, english, chinese)):
                params = {'userId': user, 'searchTerm': query, 'includeItemTypes': 'Movie', 'limit': 15}
                items = self.jellyfin('/Items', params={**params, 'recursive': 'true', 'fields': 'ProviderIds'}, token=token)['Items']
                hints = self.jellyfin('/Search/Hints', params=params, token=token)['SearchHints']
                search_ids = [one['Id'] for one in items if (one.get('ProviderIds') or {}).get('Tmdb') == tmdb]
                hint_ids = [one['Id'] for one in hints if one['Id'] in search_ids]
                entries.append({'query': query, 'tmdb': tmdb, 'items': search_ids, 'hints': hint_ids})
                assert len(search_ids) == len(hint_ids) == 1, (query, items, hints)
                ids.update(search_ids)
            assert len(ids) == 1, (tmdb, ids)
        (self.directory / 'search-result.json').write_text(json.dumps(entries, ensure_ascii=False, indent=2))
        print(json.dumps(entries, ensure_ascii=False, indent=2))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('directory', type=Path)
    parser.add_argument('action', choices=('bootstrap', 'fixtures', 'metadata', 'search-config', 'aliases', 'search'))
    parser.add_argument('--fixture-video', type=Path)
    args = parser.parse_args()
    lab = Lab(args.directory)
    if args.action == 'fixtures':
        if not args.fixture_video:
            parser.error('fixtures requires --fixture-video')
        return lab.fixtures(args.fixture_video)
    return {'bootstrap': lab.bootstrap, 'metadata': lab.verify_metadata, 'search-config': lab.configure_search,
            'aliases': lab.set_aliases, 'search': lab.verify_search}[args.action]()


if __name__ == '__main__':
    main()
