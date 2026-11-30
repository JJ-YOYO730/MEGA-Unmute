"""Prepare only a newly copied, marked artifacts profile; never open source audio."""
import json
import pathlib
import re
import sqlite3
import sys
from datetime import datetime

root = pathlib.Path(sys.argv[1]).resolve()
artifacts = pathlib.Path(__file__).resolve().parents[1] / 'artifacts'
if not root.is_relative_to(artifacts) or not (root / '.unmute-test-copy').is_file():
    raise SystemExit('Expected a marked artifacts profile.')
audio = str(root / 'fixture-media' / 'synthetic-silence.wav')


def isolate(value, key=''):
    if isinstance(value, dict):
        return {k: isolate(v, k) for k, v in value.items()}
    if isinstance(value, list):
        return [isolate(v, key) for v in value]
    if isinstance(value, str) and re.match(r'^[A-Za-z]:[\\/]|^\\\\', value):
        if key in ('WavPath', 'SnapshotPath'):
            return audio
        name = value.replace('\\', '/').rstrip('/').split('/')[-1]
        return str(root / 'fixture-media' / name)
    return value


for name in ('scan-inbox', 'capture-fixture', 'exports'):
    (root / name).mkdir(exist_ok=True)
if any((root / 'scan-inbox').iterdir()):
    raise SystemExit('Expected a fresh empty scan inbox.')
for name in ('settings.json', 'capture-settings.json'):
    path = root / name
    config = isolate(json.loads(path.read_text(encoding='utf-8-sig')))
    if name == 'settings.json':
        config.update(InputDirectories=[str(root / 'scan-inbox')], OutputDirectory=str(root / 'exports'),
                      ApiBaseUrl='', TextApiBaseUrl='', AutoGenerateMinutes=False, AutoProcessNewRecordings=False)
    else:
        config.update(ArchiveRoot=str(root / 'capture-fixture'), AutoRecordMeetings=False)
    path.write_text(json.dumps(config, ensure_ascii=False, indent=2), encoding='utf-8')

changes = {}
for path in root.glob('*.db'):
    with sqlite3.connect(path) as db:
        if path.name == 'voices.db':
            # Historical voice vectors must not contaminate deterministic enrollment checks.
            changes['historicalVoiceSamplesRemoved'] = db.execute('SELECT count(*) FROM voice_samples').fetchone()[0]
            db.execute('DELETE FROM voice_samples')
        for (table,) in db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'").fetchall():
            quoted = '"' + table.replace('"', '""') + '"'
            columns = [r[1] for r in db.execute(f'PRAGMA table_info({quoted})')]
            if 'payload' not in columns:
                continue
            for rowid, payload in db.execute(f'SELECT rowid,payload FROM {quoted}').fetchall():
                value = isolate(json.loads(payload))
                # A pristine offline fixture starts without historical recovery work.
                if path.name == 'agent.db' and table in ('recordings', 'chunks'):
                    complete = 8 if table == 'recordings' else 3
                    needs_reset = value.get('State') in ((9, 10, 11, 12) if table == 'recordings' else (1, 4, 5, 6, 7))
                    if needs_reset:
                        changes[table] = changes.get(table, 0) + 1
                        value.update(State=complete, Error=None)
                db.execute(f'UPDATE {quoted} SET payload=? WHERE rowid=?',
                           (json.dumps(value, ensure_ascii=False), rowid))
        if path.name == 'meetings.db':
            changes['historicalJobsRemoved'] = db.execute('SELECT count(*) FROM jobs WHERE state IN (1,2,4,5)').fetchone()[0]
            db.execute('DELETE FROM jobs WHERE state IN (1,2,4,5)')
            versions = {v['Id']: v for (p,) in db.execute('SELECT payload FROM versions') for v in [json.loads(p)]}
            for (payload,) in db.execute('SELECT payload FROM meetings'):
                meeting = json.loads(payload)
                version = versions.get(meeting.get('CurrentVersionId'))
                if version is None or version.get('IsPartial'):
                    continue
                capture_root = (meeting.get('Capture') or {}).get('ArchiveRoot')
                output = (pathlib.Path(capture_root) / '转写与纪要' if capture_root else root / 'exports').resolve()
                if not output.is_relative_to(root):
                    raise SystemExit('Archive escaped the disposable profile.')
                stem = re.sub(r'[.<>:"/\\|?*\x00-\x1f]', '_', pathlib.Path(meeting['RecordingName']).stem).strip()[:64].rstrip() or '录音'
                directory = output / '会议纪要' / (stem + '_' + meeting['Id'].replace('-', ''))
                directory.mkdir(parents=True, exist_ok=True)
                for field, extension in (('Html', 'html'), ('PlainText', 'txt')):
                    (directory / ('会议纪要.' + extension)).write_text(version['Artifact'][field], encoding='utf-8')
            meetings = [json.loads(p) for (p,) in db.execute('SELECT payload FROM meetings')]
            latest = max((m for m in meetings if m.get('CurrentVersionId') in versions and m.get('StartUtc')),
                         key=lambda m: datetime.fromisoformat(m['StartUtc']))
            version = versions[latest['CurrentVersionId']]
            decisions = json.loads(version['Artifact']['DataJson'])['decisions']
            for decision in decisions:
                evidence = next((e for e in version['Artifact']['Auxiliary']['DecisionEvidence'] if e['Text'] == decision['outcome']), None)
                line = next((l for l in latest['Source']['Lines'] if evidence and l['Id'] == evidence['LineIds'][0]), None)
                if line and line.get('ReliableTiming') and not line.get('RecognitionWarning') and line['EndMs'] - line['StartMs'] >= 800:
                    # Exercise the legacy optional range check with silence, never a real recording.
                    (root / 'fixture-media' / 'real-excerpt.json').write_text(json.dumps({
                        'utteranceId': line['UtteranceId'], 'wavePath': audio, 'synthetic': True}), encoding='utf-8')
                    break
(root / 'fixture-preparation.json').write_text(json.dumps(changes, indent=2), encoding='utf-8')
