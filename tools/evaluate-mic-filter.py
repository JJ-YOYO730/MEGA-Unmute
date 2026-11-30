"""Replay approved stereo sources and compare the two C# transcript projections."""
import argparse
import csv
import json
import os
import shutil
import subprocess
import tempfile
import wave
from collections import Counter
from importlib import import_module
from pathlib import Path
from uuid import uuid4

import numpy as np
from voice_eval_audio import AudioReplay, NativeModels, digest, read_channels, select_voice

voice = import_module('evaluate-voice')
ARTIFACTS = Path(__file__).resolve().parents[1] / 'artifacts'
BASELINE = '8400dd4e8ea22abc72e054b1242e889abe9eec4b'


def turn(chunk, start, end, speaker=None):
    clock = chunk['StartSample'] // 16
    return dict(Id=str(uuid4()), ChunkId=chunk['Id'], OriginalText='', RawSpeakerId=speaker,
                StartMs=clock + start, EndMs=clock + end, LocalStartMs=start, LocalEndMs=end)


def scene(cohort, streams, labels, train, native, self_id):
    chunks, lines, scopes = [], [], []
    for chunk, raw, frames in streams:
        pc = dict(chunk, Id=str(uuid4()), Channel=2)
        chunks.extend((dict(chunk, Channel=1, MicrophoneSelfPersonId=self_id), pc))
        lines.extend(raw)
        lines.extend(turn(pc, a // 16, min(b // 16, chunk['DurationMs'])) for a, b in native.speech(frames[:, 1]))
        spoken = [row for row in raw if row.get('RawSpeakerId')]
        for speaker, group in voice.group_rows(spoken, lambda row: row['RawSpeakerId']).items():
            spans = voice.pooled_ranges(span for row in group if
                                        (span := voice.single_voice_range(row, chunk, raw, False)) is not None)
            vector = native.embedding(select_voice(frames[:, 0], spans, voice.MINIMUM_VOICE_MS))
            scopes.append(dict(ChunkId=chunk['Id'], Speaker=speaker, Embedding=None if vector is None else vector.tolist(),
                               Ranges=[dict(StartMs=a, EndMs=b) for a, b in spans]))
    return dict(Cohort=cohort, Chunks=chunks, Lines=lines, Scopes=scopes, Labels=labels, Training=train)


def prepare(snapshot, root, runtime, work):
    settings = json.loads((snapshot / 'settings.json').read_text(encoding='utf-8-sig'))
    self_id = voice.recorded_self(snapshot)
    people = {row['id'] for row in voice.read(snapshot, 'voices.db', 'SELECT id FROM persons')}
    recordings = {r['Id']: r for r in voice.payloads(snapshot, 'recordings')}
    chunks = {c['Id']: c for c in voice.payloads(snapshot, 'chunks')}
    sources = [(r['recording_id'], json.loads(r['payload'])) for r in
               voice.read(snapshot, 'agent.db', 'SELECT recording_id,payload FROM sources')]
    folds = voice.meeting_folds(recordings.values(), chunks.values(), sources)
    preprocess = settings['PreprocessingVersion'] + voice.QUALITY_VERSION
    samples, _ = voice.sample_rows(snapshot, settings, people, chunks, folds)
    profile = [r for r in voice.read(snapshot, 'voices.db', 'SELECT person_id, model_version, ranges_json FROM voice_samples')
               if r['person_id'] == self_id]
    stats = dict(samples=len(profile), duration_ms=sum(b - a for r in profile for a, b in voice.pooled_ranges(
        (span['StartMs'], span['EndMs']) for span in json.loads(r['ranges_json']))),
        models=dict(Counter(r['model_version'] for r in profile)))
    def training(fold):
        return [dict(PersonId=s['person_id'], Embedding=s['embedding'].tolist(), ModelVersion=voice.MODEL,
                     PreprocessingVersion=preprocess) for s in samples if s['fold'] != fold]
    captures = {r['Id'] for r in recordings.values() if r.get('Capture') and r.get('ChannelLayout') == 1}
    raw = voice.payloads(snapshot, 'utterances')
    labels = voice.group_rows((r for r in voice.manual_annotations(raw, people) if r['RecordingId'] in captures),
                              lambda r: r['RecordingId'])
    raw_by_chunk = voice.group_rows(raw, lambda r: r['ChunkId'])
    with (ARTIFACTS / 'voice-input/labels.csv').open(encoding='utf-8-sig', newline='') as file:
        csv_rows = voice.group_rows(csv.DictReader(file), lambda row: row['file'])
    inventory = dict(audio_root_available=root.is_dir(), snapshot_labels=sum(map(len, labels.values())),
                     csv_labels=sum(map(len, csv_rows.values())))
    scenes = []
    if inventory['audio_root_available']:
        locations = voice.group_rows((p for p in root.rglob('*') if p.resolve().is_relative_to(root) and p.is_file()),
                                     lambda p: p.name.casefold())
        approved_sources = [(rid, dict(s, Path=str(p))) for rid, s in sources for p in
                            locations.get(Path(s['Path']).name.casefold(), ())]
        audio = AudioReplay(runtime, [root], work, recordings, chunks, approved_sources)
        masks = ('Id', 'ChunkId', 'Index', 'RawSpeakerId', 'StartMs', 'EndMs', 'LocalStartMs', 'LocalEndMs', 'TimingWarning', 'IsOverlapping')
        with NativeModels(runtime) as native:
            for rid, marked in labels.items():
                streams = [(c, [{k: row[k] for k in masks if k in row} | {'OriginalText': ''}
                                for row in raw_by_chunk[c['Id']]], audio.read(c)[1])
                           for c in chunks.values() if c['RecordingId'] == rid and c.get('Channel', 0) == 0]
                if not streams or any(frames is None or frames.shape[1] != 2 or c['State'] != voice.COMPLETE
                                      for c, _, frames in streams):
                    continue
                truth = {r['Id']: 'self' if r['ManualPersonId'] == self_id else 'other' for r in marked}
                scenes.append(scene('snapshot', streams, truth, training(folds[rid]), native, self_id))
            hash_folds = {(r.get('ContentHash') or '').casefold(): folds[rid] for rid, r in recordings.items()}
            for name, marked in csv_rows.items():
                path = (root / name).resolve()
                if not path.is_relative_to(root) or not path.is_file():
                    continue
                sha = digest(path)
                decoded = audio.decode(path, sha)
                with wave.open(str(decoded)) as wav:
                    frames = read_channels(decoded, 0, wav.getnframes())
                if frames.shape[1] != 2:
                    raise ValueError('expected labelled left-mic/right-computer stereo')
                chunk = dict(Id=str(uuid4()), StartSample=0, SampleCount=len(frames), SampleRate=16000,
                             DurationMs=len(frames) // 16, State=voice.COMPLETE)
                turns, truth = [], {}
                for start, end, label in sorted((int(r['start_ms']), int(r['end_ms']), r['label']) for r in marked):
                    if not (0 <= start < end <= chunk['DurationMs'] and label in ('self', 'other', 'overlap')
                            and (not turns or start >= turns[-1]['LocalEndMs'])):
                        raise ValueError('invalid or overlapping labelled interval')
                    item = turn(chunk, start, end, str(len(turns)))
                    turns.append(item)
                    truth[item['Id']] = label
                gaps = zip([0] + [t['LocalEndMs'] for t in turns], [t['LocalStartMs'] for t in turns] + [chunk['DurationMs']])
                speech = native.speech(frames[:, 0])
                for start, end in gaps:
                    for a, b in speech:
                        left, right = max(start, a // 16), min(end, b // 16)
                        if left < right:
                            turns.append(turn(chunk, left, right))
                scenes.append(scene('csv', [(chunk, turns, frames)], truth, training(hash_folds.get(sha)), native, self_id))
        inventory['audio'] = dict(audio.inventory)
    evidence_settings = {key: settings[key] for key in ('VoiceSimilarityThreshold', 'VoiceMarginThreshold') if key in settings}
    return dict(Self=self_id, Settings=evidence_settings, Model=voice.MODEL, Preprocessing=preprocess, Scenes=scenes), inventory, stats


def metrics(rows, stage):
    self_rows = [r for r in rows if r['label'] != 'other']
    other = [r for r in rows if r['label'] == 'other']
    hidden = sum(r[stage] == 'hidden' for r in other)
    return dict(n=len(rows), self_n=len(self_rows), self_hidden=sum(r[stage] == 'hidden' for r in self_rows),
                self_recall_pct=voice.percentage(sum(r[stage] == 'self' for r in self_rows), len(self_rows)),
                other_n=len(other), other_hidden_pct=voice.percentage(hidden, len(other)),
                other_retained_pct=voice.percentage(len(other) - hidden, len(other)),
                unconfirmed_pct=voice.percentage(sum(r[stage] == 'unconfirmed' for r in rows), len(rows)))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--audio-root', required=True, type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='unmute-mic-eval-', dir=ARTIFACTS) as temp:
        work = Path(temp)
        snapshot = work / 'snapshot'
        snapshot.mkdir()
        source = ARTIFACTS / 'migration-build/claude-mra/data3'
        for name in ('agent.db', 'voices.db', 'assistant.db', 'settings.json'):
            shutil.copyfile(source / name, snapshot / name)
            if (source / (name + '-wal')).exists():
                shutil.copyfile(source / (name + '-wal'), snapshot / (name + '-wal'))
        inputs, inventory, profile = prepare(snapshot, args.audio_root.resolve(), ARTIFACTS / 'publish/0.29.1/win-x64', work)
        baseline = work / 'Baseline.cs'
        cs = subprocess.check_output(['git', 'show', BASELINE + ':src/MeetingAudioAgent.Core/Domain/TranscriptSpeechProjection.cs'],
                                     cwd=ARTIFACTS.parent, encoding='utf-8')
        baseline.write_text(cs.replace('TranscriptSpeechProjection', 'BaselineProjection')
                            .replace('TranscriptSpeechView', 'BaselineSpeechView'), encoding='utf-8')
        (work / 'input.json').write_text(json.dumps(inputs), encoding='utf-8')
        subprocess.run([str(ARTIFACTS / 'migration-build/sdk/dotnet.exe'), 'test', 'tests/MeetingAudioAgent.Tests',
                        '-c', 'Release', '--no-restore', '--filter', 'FullyQualifiedName~MicrophoneFilterReplay',
                        f'-p:MicFilterBaseline={baseline}', f'-p:OutputPath={work / "bin"}'],
                       cwd=ARTIFACTS.parent, check=True, env={**os.environ, 'UNMUTE_MIC_EVAL_DIR': str(work), 'DOTNET_CLI_HOME': str(work)})
        result = json.loads((work / 'decisions.json').read_text(encoding='utf-8'))
    rows = result['turns']
    groups = dict(all=rows, **voice.group_rows(rows, lambda r: r['cohort']))
    for name, low, high in (('<1.5s', 0, 1499), ('1.5–3s', 1500, 3000), ('>3s', 3001, float('inf'))):
        groups[name] = [r for r in rows if low <= (r['duration_ms'] or -1) <= high]
    scores = [r['score'] for r in rows if r['label'] != 'other' and r['score'] is not None]
    report = dict(status='evaluated' if rows else 'no_replay_data', baseline=BASELINE, inventory=inventory, profile=profile, **result,
                  self_score=dict(n=len(scores), **dict(zip(('min', 'p5', 'median'),
                                    np.quantile(scores, [0, .05, .5]).tolist() if scores else [None]*3))),
                  metrics={name: {stage: metrics(group, stage) for stage in ('before', 'after')}
                           for name, group in groups.items()})
    output = ARTIFACTS / 'verification/0.30.0-m1/mic-filter-eval.json'
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()
