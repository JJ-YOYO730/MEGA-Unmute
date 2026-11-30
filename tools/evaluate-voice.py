#!/usr/bin/env python3
"""Leave one meeting out at a time using a consistent, isolated SQLite snapshot.

Cached diagnostic cohort (Python 3.11+ and NumPy):
  python -B tools/evaluate-voice.py --snapshot <snapshot-dir>
Candidate replay using the application's packaged FFmpeg and local speech models:
  python -B tools/evaluate-voice.py --snapshot <snapshot-dir> --runtime-dir <win-x64-dir> \
      --audio-root <approved-audio-dir> --output <report.json>

Labelled stereo recordings (one complete meeting per file, left microphone/right computer):
  python -B tools/evaluate-voice.py --labels artifacts/voice-input/labels.csv --runtime-dir artifacts/publish/0.22.0/win-x64
CSV columns: file,start_ms,end_ms,label (self, other, overlap = self speaking with computer).
Each held-out meeting uses only self-alone enrollment from other meetings. Reports include per-turn levels.
"""

import argparse
import csv
import json
import math
import sqlite3
import tempfile
import time
import wave
from collections import Counter, defaultdict
from contextlib import closing
from pathlib import Path

import numpy as np

from voice_eval_audio import AudioReplay, NativeModels, digest, live_data_directory, read_channels, select_voice


MODEL = 'campplus-zh-cn-16k-f682b514c05d947e-sherpa2.0.1'
QUALITY_VERSION = '/pcm16-16k-mono-range-quality-v1'
AUTO = (np.float32(.65), np.float32(.10))
ADVISORY = (np.float32(.55), np.float32(.05))
CLUSTER_MINIMUM = np.float32(.65)
MINIMUM_VOICE_MS = 2500
COMPLETE = 3
MANUAL = 2


def read(snapshot, db, sql):
    file = snapshot / db
    journal = file.with_suffix('.db-wal')
    if journal.is_file() and journal.stat().st_size:
        raise ValueError(f'{db} has a pending WAL. Use a consistent SQLite backup.')
    with closing(sqlite3.connect(file.as_uri() + '?mode=ro&immutable=1', uri=True)) as conn:
        conn.row_factory = sqlite3.Row
        return conn.execute(sql).fetchall()


def payloads(snapshot, table):
    return [json.loads(row['payload'])
            for row in read(snapshot, 'agent.db', f'SELECT payload FROM {table} ORDER BY rowid')]


def meeting_folds(recordings, chunks, sources):
    """Keep linked pieces and duplicate audio together across training and test."""
    parent = {row['Id']: row['Id'] for row in recordings}

    def find(item):
        while item != parent[item]:
            parent[item] = parent[parent[item]]
            item = parent[item]
        return item

    def union(first, second):
        if first in parent and second in parent:
            a, b = sorted((find(first), find(second)))
            parent[b] = a

    def union_hashes(rows):
        prior = {}
        for rid, sha in rows:
            if sha:
                union(rid, prior.setdefault(sha.casefold(), rid))

    for row in recordings:
        union(row['Id'], row.get('CombinedRecordingId'))
        for part in row.get('SegmentRecordingIds') or []:
            union(row['Id'], part)
    for row in chunks:
        union(row['RecordingId'], row.get('SourceRecordingId'))
    union_hashes((row['Id'], row.get('ContentHash')) for row in recordings)
    union_hashes((row['RecordingId'], row.get('Sha256')) for row in chunks)
    union_hashes((rid, row.get('Sha256')) for rid, row in sources)
    return {recording: find(recording) for recording in parent}


def unit(vector):
    norm = np.linalg.norm(vector.astype(np.float64))
    if not math.isfinite(norm) or norm < 1e-10:
        raise ValueError('non-finite or zero cached embedding')
    return (vector / norm).astype(np.float32)


def centroid(vectors):
    return unit(np.mean([unit(vector) for vector in vectors], axis=0, dtype=np.float64).astype(np.float32))


def cosine(left, right):
    return np.float32(np.clip(np.dot(left.astype(np.float64), right.astype(np.float64)), -1, 1))


def profile_centers(samples):
    groups = defaultdict(list)
    for sample in samples:
        groups[sample['person_id']].append(sample['embedding'])
    return {person: centroid(vectors) for person, vectors in groups.items()}


def classify(query, profiles, automatic=AUTO, advisory=ADVISORY, *, historic=False):
    if query is None or not profiles:
        return None, 'unknown'
    query = unit(query)
    ranked = sorted(((person, cosine(query, profile)) for person, profile in profiles.items()),
                    key=lambda entry: (-entry[1], entry[0]))
    if historic and len(ranked) == 1:
        person, score = ranked[0]
        return (person, 'auto') if score >= automatic[0] else (None, 'unknown')
    return classify_ranked(ranked, automatic, advisory)


def classify_ranked(ranked, automatic, advisory):
    best, score = ranked[0]
    if len(ranked) == 1:
        if score >= automatic[0] + np.float32(.08):
            return best, 'auto'
        return (best, 'advisory') if score >= automatic[0] else (None, 'unknown')
    gap = score - ranked[1][1] + np.float32(1e-7)
    if score >= automatic[0] and gap >= automatic[1]:
        return best, 'auto'
    if advisory is not None and score >= advisory[0] and gap >= advisory[1]:
        return best, 'advisory'
    return None, 'unknown'


def classify_references(query, references):
    """Offline challenger. Each person has one rank, even with many clips in one meeting."""
    if query is None or not references:
        return None, 'unknown'
    ranked = []
    independent_support = {}
    query = unit(query)
    for person, samples in references.items():
        by_meeting = {}
        for sample in samples:
            score = cosine(query, unit(sample['embedding']))
            fold = sample['fold']
            by_meeting[fold] = max(score, by_meeting.get(fold, -1))
        strongest = sorted(by_meeting.values(), reverse=True)
        ranked.append((person, strongest[0]))
        independent_support[person] = len(strongest) > 1 and strongest[1] >= ADVISORY[0]
    ranked.sort(key=lambda entry: (-entry[1], entry[0]))
    # Require stronger evidence without reference support from a second meeting.
    threshold = AUTO[0] if independent_support[ranked[0][0]] or len(ranked) == 1 else AUTO[0] + np.float32(.08)
    return classify_ranked(ranked, (threshold, AUTO[1]), ADVISORY)


def complete_link(nodes):
    """Cluster only across chunks. A single similar bridge cannot join two groups."""
    vectors = [unit(node['embedding']) for node in nodes]
    parts = [(i,) for i in range(len(nodes))]
    links = {}
    for i, first in enumerate(nodes):
        for j in range(i + 1, len(nodes)):
            # During replay the held-out identities are masked, including manually locked ones.
            links[i, j] = float(cosine(vectors[i], vectors[j])) if first['chunk_key'] != nodes[j]['chunk_key'] else -2.0
    while len(parts) > 1:
        best, neg_i, neg_j = max((min(links[min(a, b), max(a, b)] for a in left for b in right), -i, -j)
                         for i, left in enumerate(parts) for j, right in enumerate(parts) if i < j)
        if best < CLUSTER_MINIMUM:
            break
        i, j = -neg_i, -neg_j
        parts[i] += parts.pop(j)
    result = {}
    for part in parts:
        vector = centroid([vectors[index] for index in part]) if len(part) > 1 else vectors[part[0]]
        result.update({nodes[index]['lookup']: vector for index in part})
    return result, len(parts)


def valid_range(line, chunk):
    start, end = line.get('LocalStartMs'), line.get('LocalEndMs')
    if start is None or end is None or not 0 <= start < end <= chunk['DurationMs']:
        return None
    if line.get('TimingWarning') or line.get('IsOverlapping'):
        return None
    return start, end


def overlaps(interval, line):
    start, end = line.get('LocalStartMs'), line.get('LocalEndMs')
    return start is not None and end is not None and interval[0] < end and start < interval[1]


def single_voice_range(line, chunk, lines, use_manual_labels):
    span = valid_range(line, chunk)
    if span is None or any(span[0] >= quiet['StartMs'] and span[1] <= quiet['EndMs']
                           for quiet in chunk.get('NonSpeechRanges') or ()):
        return None
    for other in lines:
        if other['Id'] == line['Id'] or not overlaps(span, other):
            continue
        if other.get('IsOverlapping') or other.get('RawSpeakerId') != line.get('RawSpeakerId'):
            return None
        if use_manual_labels and other.get('ManualPersonId') and other['ManualPersonId'] != line.get('ManualPersonId'):
            return None
    return span


def pooled_ranges(ranges):
    merged = []
    for start, end in sorted(set(ranges)):
        if merged and merged[-1][1] >= start:
            merged[-1] = (merged[-1][0], max(merged[-1][1], end))
        else:
            merged.append((start, end))
    return merged[:256]


def sample_rows(snapshot, settings, people, chunks, folds):
    accepted = []
    rejected = Counter()
    preprocessing = settings['PreprocessingVersion'] + QUALITY_VERSION
    for row in read(snapshot, 'voices.db', 'SELECT * FROM voice_samples ORDER BY rowid'):
        data = dict(row)
        chunk = chunks.get(data['chunk_id'])
        if data.get('is_paused'):
            rejected['paused'] += 1
            continue
        if data['user_confirmed'] != 1 or data['person_id'] not in people:
            rejected['no_confirmed_profile'] += 1
            continue
        if data['model_version'] != MODEL or data['preprocessing_version'] != preprocessing:
            rejected['incompatible_version'] += 1
            continue
        if (chunk is None or data['recording_id'] != chunk['RecordingId']
                or data['source_hash'].casefold() != chunk['Sha256'].casefold()):
            rejected['unknown_or_mismatching_chunk'] += 1
            continue
        if data['dimensions'] != 192 or len(data['embedding']) != 192 * 4:
            rejected['invalid_dimensions'] += 1
            continue
        data['embedding'] = np.frombuffer(data['embedding'], dtype='<f4')
        try:
            unit(data['embedding'])
        except ValueError:
            rejected['invalid_embedding'] += 1
            continue
        data['fold'] = folds[data['recording_id']]
        data['chunk_key'] = chunk['Sha256'].casefold()
        data['lookup'] = data['id']
        data['ranges'] = [(row['StartMs'], row['EndMs']) for row in json.loads(data['ranges_json'])]
        accepted.append(data)
    return accepted, rejected


def percentage(part, total):
    return round(100 * part / total, 4) if total else None


def recognize(rows, self_id):
    n = len(rows)
    auto = [row for row in rows if row['tier'] == 'auto']
    advisory = [row for row in rows if row['tier'] == 'advisory']
    auto_ok = sum(row['prediction'] == row['truth'] for row in auto)
    advisory_ok = sum(row['prediction'] == row['truth'] for row in advisory)
    auto_wrong = len(auto) - auto_ok
    total_wrong = auto_wrong + len(advisory) - advisory_ok
    self_rows = [row for row in rows if self_id and row['truth'] == self_id]
    self_auto = sum(row['tier'] == 'auto' and row['prediction'] == self_id for row in self_rows)
    self_available = sum(row['prediction'] == self_id for row in self_rows)
    closure = [row for row in rows if row['has_training']]
    return {'n': n, 'automatically_correct': auto_ok, 'automatic_accuracy_pct': percentage(auto_ok, n),
            'automatically_wrong': auto_wrong, 'automatic_wrong_pct': percentage(auto_wrong, n),
            'wrong_among_automatic_pct': percentage(auto_wrong, len(auto)),
            'advisory_count': len(advisory), 'advisory_correct': advisory_ok,
            'advisory_precision_pct': percentage(advisory_ok, len(advisory)),
            'combined_correct': auto_ok + advisory_ok, 'combined_accuracy_pct': percentage(auto_ok + advisory_ok, n),
            'combined_wrong': total_wrong, 'combined_wrong_pct': percentage(total_wrong, n),
            'unknown': n - len(auto) - len(advisory),
            'without_cross_meeting_profile': n - len(closure),
            'unregistered_auto_accepts': sum(not r['has_training'] and r['tier'] == 'auto' for r in rows),
            'without_query_embedding': sum(not row['query_available'] for row in rows),
            'with_cross_meeting_profile_pct': percentage(len(closure), n),
            'cross_meeting_profile_subset_accuracy_pct': percentage(sum(row['truth'] == row['prediction'] for row in closure),
                                                                   len(closure)),
            'self_n': len(self_rows), 'self_auto_correct': self_auto,
            'self_auto_accuracy_pct': percentage(self_auto, len(self_rows)),
            'self_including_advisory_correct': self_available,
            'self_including_advisory_accuracy_pct': percentage(self_available, len(self_rows))}


def evaluate(samples, self_id, query_nodes, training_samples, test_keys, automatic=AUTO, advisory=ADVISORY,
             use_clustering=True, compare_references=False):
    started = time.perf_counter()
    grouped = defaultdict(list)
    for sample in samples:
        grouped[sample['fold']].append(sample)
    results = []
    cluster_total = 0
    fold_details = []
    for fold_no, (held_out, tests) in enumerate(sorted(grouped.items()), 1):
        train = [sample for sample in training_samples if sample['fold'] != held_out]
        if {sample['chunk_key'] for sample in train} & {sample['chunk_key'] for sample in tests}:
            raise ValueError('held-out audio leaked across meeting group boundaries')
        # Exact vectors obtained from duplicate audio must not cross the holdout boundary either.
        if {sample['embedding'].tobytes() for sample in train} & {sample['embedding'].tobytes() for sample in tests}:
            raise ValueError('identical training and held-out vectors lack a common source fingerprint')
        profiles = group_rows(train, lambda sample: sample['person_id']) if compare_references else profile_centers(train)
        nodes = query_nodes.get(held_out, [])
        if use_clustering:
            queries, cluster_count = complete_link(nodes)
        else:
            queries = {node['lookup']: node['embedding'] for node in nodes}
            cluster_count = len(queries)
        cluster_total += cluster_count
        for test in tests:
            truth = test['person_id']
            query = queries.get(test_keys.get(test['lookup']))
            if compare_references:
                prediction, tier = classify_references(query, profiles)
            else:
                prediction, tier = classify(query, profiles, automatic, advisory, historic=not use_clustering and advisory is None)
            results.append(dict(truth=truth, prediction=prediction, tier=tier,
                                has_training=truth in profiles, query_available=query is not None))
        fold_details.append({'fold': fold_no, 'held_out': len(tests), 'train': len(train),
                             'query_nodes': len(nodes), 'clusters': cluster_count})
    return {**recognize(results, self_id), 'cluster_total': cluster_total, 'folds': fold_details,
            'cached_evaluation_ms': round((time.perf_counter() - started) * 1000, 1)}


def manual_annotations(lines, people):
    return [line for line in lines if line.get('IdentitySource') == MANUAL and line.get('ManualPersonId') in people]


def group_rows(rows, key):
    result = defaultdict(list)
    for row in rows:
        result[key(row)].append(row)
    return result


def recorded_self(snapshot):
    if not (snapshot / 'assistant.db').is_file():
        return None
    table = read(snapshot, 'assistant.db', "SELECT 1 FROM sqlite_master WHERE name = 'followup_settings'")
    if not table:
        return None
    rows = read(snapshot, 'assistant.db', 'SELECT payload FROM followup_settings ORDER BY id LIMIT 1')
    return json.loads(rows[0]['payload']).get('SelfPersonId') if rows else None


def prepare_enrollment(annotations, chunks, folds, by_chunk, samples, audio, model):
    counts = Counter()
    existing = {(sample['fold'], sample['chunk_key'], sample['person_id']) for sample in samples}
    added = []
    for (chunk_id, person), marked in group_rows(annotations, lambda row: (row['ChunkId'], row['ManualPersonId'])).items():
        chunk = chunks.get(chunk_id)
        if chunk is None or chunk['State'] != COMPLETE:
            continue
        confirmed = []
        for line in marked:
            span = single_voice_range(line, chunk, by_chunk[chunk_id], use_manual_labels=True)
            if span is not None and span[1] - span[0] >= MINIMUM_VOICE_MS:
                confirmed.append(span)
        if not confirmed:
            continue
        counts['eligible_origin_rows'] += 1
        fold = folds[chunk['RecordingId']]
        chunk_key = chunk['Sha256'].casefold()
        key = (fold, chunk_key, person)
        if key in existing:
            counts['origin_already_present'] += 1
            continue
        pcm, _ = audio.read(chunk)
        if pcm is None:
            counts['verified_audio_missing'] += 1
            continue
        vector = model.embedding(select_voice(pcm, pooled_ranges(confirmed), MINIMUM_VOICE_MS))
        if vector is None:
            counts['signal_quality_rejected'] += 1
            continue
        existing.add(key)
        added.append(dict(fold=fold, chunk_key=chunk_key, person_id=person, embedding=unit(vector)))
    counts['added'] = len(added)
    return added, counts


def anchor_scope_keys(samples, by_chunk):
    keys = {}
    for sample in samples:
        marked = by_chunk[sample['chunk_id']]
        speakers = {row['RawSpeakerId'] for row in marked if row.get('IdentitySource') == MANUAL
                    and row.get('ManualPersonId') == sample['person_id'] and row.get('RawSpeakerId')
                    and any(overlaps(span, row) for span in sample['ranges'])}
        if len(speakers) == 1:
            keys[sample['lookup']] = (sample['chunk_key'], speakers.pop())
    return keys


def replay_nodes(samples, chunks, by_chunk, folds, audio, model):
    groups = {sample['fold'] for sample in samples}
    by_origin = defaultdict(list)
    for chunk in chunks.values():
        fold = folds[chunk['RecordingId']]
        chunk_key = chunk['Sha256'].casefold()
        if fold in groups and chunk['State'] == COMPLETE and by_chunk[chunk['Id']]:
            by_origin[(fold, chunk_key)].append(chunk)
    queries = defaultdict(list)
    counts = Counter()
    for (fold, chunk_key), aliases in by_origin.items():
        # A continued meeting can contain another copy of the same ASR chunk. Use its most complete view once.
        chunk = min(aliases, key=lambda row: (-len(by_chunk[row['Id']]), bool(row.get('SourceRecordingId')), row['Id']))
        all_lines = by_chunk[chunk['Id']]
        eligible = group_rows((line for line in all_lines if line.get('RawSpeakerId')),
                              lambda row: row['RawSpeakerId'])
        if not eligible:
            continue
        pcm, _ = audio.read(chunk)
        if pcm is None:
            counts['scopes_missing_verified_audio'] += len(eligible)
            continue
        for speaker, rows in eligible.items():
            spans = pooled_ranges(span for line in rows if
                                  (span := single_voice_range(line, chunk, all_lines, use_manual_labels=False)) is not None)
            vector = model.embedding(select_voice(pcm, spans, MINIMUM_VOICE_MS))
            if vector is None:
                counts['scopes_rejected_quality'] += 1
                continue
            first = min((line['StartMs'] if line['StartMs'] is not None else chunk['StartMs'],
                         chunk['Index'], line['Index']) for line in rows)
            queries[fold].append(dict(lookup=(chunk_key, speaker), chunk_key=chunk_key, embedding=unit(vector),
                                      order=first))
            counts['scopes_with_embedding'] += 1
    for nodes in queries.values():
        nodes.sort(key=lambda node: node['order'])
    return queries, counts


def energy_db(signal):
    rms = np.sqrt(np.mean(np.square(signal.astype(np.float64) / 32768)))
    return float(20 * np.log10(max(rms, 1e-9)))


def microphone_turn(native, frames, right_regions, fold, start_ms, end_ms, is_self):
    start, end = start_ms * 16, end_ms * 16
    left, right = frames[start:end].T
    left_db, right_db = energy_db(left), energy_db(right)
    return dict(fold=fold, start_ms=start_ms, end_ms=end_ms, is_self=is_self,
                left_dbfs=round(left_db, 2), right_dbfs=round(right_db, 2), margin_db=round(left_db - right_db, 2),
                left_dominant=left_db >= -45 and left_db - right_db >= 12,
                right_speech=any(a < end and start < b for a, b in right_regions),
                embedding=native.embedding(select_voice(left, [(0, end_ms - start_ms)], 3000)))


def channel_rows(recordings, annotations, chunks, folds, self_id, audio, native):
    # Channel layout in the capture record proves provenance. A stereo import alone is insufficient.
    captures = {rec['Id'] for rec in recordings.values() if rec.get('Capture') and rec.get('ChannelLayout') == 1}
    capture_meetings = {folds[rid] for rid in captures}
    counts = Counter(capture_records=len(captures), capture_meetings=len(capture_meetings))
    counts['source_audio_files_verified'] = len({rec['ContentHash'].casefold() for rid in captures
                                                 if audio.source(rec := recordings[rid]) is not None})
    if not self_id:
        return [], counts
    verified_channels = {}
    seen = set()
    measurements = []
    for line in annotations:
        if line['RecordingId'] not in captures:
            continue
        chunk = chunks.get(line['ChunkId'])
        if chunk is None or chunk['State'] != COMPLETE:
            continue
        is_self = line['ManualPersonId'] == self_id
        counts['confirmed_self_rows' if is_self else 'confirmed_other_rows'] += 1
        span = valid_range(line, chunk)
        if span is None:
            counts['invalid_or_overlapping_rows'] += 1
            continue
        fold, sha = folds[line['RecordingId']], chunk['Sha256'].casefold()
        key = (fold, sha, span)
        if key in seen:
            counts['duplicate_rows'] += 1
            continue
        seen.add(key)
        _, frames = audio.read(chunk)
        if frames is None or frames.shape[1] != 2:
            counts['stereo_chunk_missing_or_unverified'] += 1
            continue
        if sha not in verified_channels:
            verified_channels[sha] = native.speech(frames[:, 1])
        turn = microphone_turn(native, frames, verified_channels[sha], fold, *span, is_self)
        turn.update(chunk_index=chunk['Index'], offset_ms=chunk['StartSample'] // 16)
        measurements.append(turn)
    counts['stereo_chunks_verified'] = len(verified_channels)
    return measurements, counts


def channel_stats(rows, decisions):
    true_self = sum(row['is_self'] for row in rows)
    true_other = len(rows) - true_self
    correct = sum(row['is_self'] and decision for row, decision in zip(rows, decisions, strict=True))
    wrong = sum(not row['is_self'] and decision for row, decision in zip(rows, decisions, strict=True))
    return dict(self_n=true_self, true_self=correct, self_accuracy_pct=percentage(correct, true_self),
                other_n=true_other, false_self=wrong, false_positive_pct=percentage(wrong, true_other),
                self_precision_pct=percentage(correct, correct + wrong),
                overall_accuracy_pct=percentage(correct + true_other - wrong, len(rows)))


def channel_result(rows, enrollment, self_id, rules=AUTO):
    # Mirrors TranscriptSpeechProjection.MicrophoneSelfFloor for independently labelled turns.
    self_floor = np.float32(.30)
    for index, (fold, turns) in enumerate(group_rows(rows, lambda row: row['fold']).items(), 1):
        profiles = profile_centers([s for s in enrollment if s['fold'] != fold])
        minimum = max(.82, rules[0] + .08) if len(profiles) == 1 else max(.75, rules[0])
        for turn in turns:
            query = turn.pop('embedding')
            # The microphone guard already raised the single-profile threshold above.
            person, _ = classify(query, profiles, (np.float32(minimum), max(np.float32(.15), rules[1])),
                                 advisory=None, historic=True)
            turn.update(fold=index, profiles=len(profiles), self_enrolled=self_id in profiles,
                        minimum=float(minimum), verified=person is not None and person == self_id,
                        self_score=float(cosine(unit(query), profiles[self_id])) if query is not None and self_id in profiles else None)
            score = turn['self_score']
            turn['filter_hidden'] = score is not None and (score < float(self_floor) or person not in (None, self_id))
    def metrics(group):
        return channel_stats(group, [row['verified'] for row in group])
    overall = metrics(rows)
    diverse = all(len({r['fold'] for r in rows if r['is_self'] == positive}) >= 2 for positive in (True, False))
    groups = group_rows(rows, lambda r: r.get('label') or ('other' if not r['is_self'] else 'overlap' if r['right_speech'] else 'self'))
    filter_self = sum(row['is_self'] and row['filter_hidden'] for row in rows)
    filter_other = sum(not row['is_self'] and not row['filter_hidden'] for row in rows)
    return {'held_out': overall, 'by_label': {label: metrics(group) for label, group in groups.items()},
            'filter': {'self_hidden': filter_self, 'self_n': overall['self_n'],
                       'other_retained': filter_other, 'other_n': overall['other_n'],
                       'other_retained_pct': percentage(filter_other, overall['other_n'])},
            'runtime_gate_passed': diverse and overall['self_accuracy_pct'] >= 95 and overall['false_positive_pct'] < 2,
            'turns': rows}


def labelled_replay(labels, runtime):
    with labels.open(encoding='utf-8-sig', newline='') as reader:
        records = csv.DictReader(reader)
        if not {'file', 'start_ms', 'end_ms', 'label'}.issubset(records.fieldnames or ()):
            raise ValueError('CSV requires file,start_ms,end_ms,label')
        meetings = group_rows(records, lambda r: (labels.parent / r['file']).resolve())
    if len(meetings) < 2:
        raise ValueError('supply at least two independently recorded meetings')
    rows, training, seen = [], [], set()
    with tempfile.TemporaryDirectory() as temp, NativeModels(runtime) as native:
        audio = AudioReplay(runtime, [labels.parent], Path(temp), {}, {}, [])
        for path, annotations in meetings.items():
            if not path.is_relative_to(labels.parent):
                raise ValueError('audio must be inside the label directory')
            key = digest(path)
            if key in seen:
                raise ValueError('duplicate audio across meetings')
            seen.add(key)
            decoded = audio.decode(path, key)
            with wave.open(str(decoded)) as source:
                if source.getnchannels() != 2:
                    raise ValueError('expected left microphone / right computer stereo')
                frames = read_channels(decoded, 0, source.getnframes())
            regions = native.speech(frames[:, 1])
            previous_end = 0
            for row in sorted(annotations, key=lambda r: int(r['start_ms'])):
                start, end, label = int(row['start_ms']), int(row['end_ms']), row['label']
                if not previous_end <= start < end <= len(frames) // 16 or label not in ('self', 'other', 'overlap'):
                    raise ValueError(f'invalid or overlapping annotation in {path.name} at {start} ms')
                previous_end = end
                turn = microphone_turn(native, frames, regions, key, start, end, label != 'other')
                rows.append(dict(turn, label=label, file=path.relative_to(labels.parent).as_posix()))
                if label == 'self' and turn['embedding'] is not None:
                    training.append(dict(turn, person_id='self'))
    return channel_result(rows, training, 'self')


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    inputs = parser.add_mutually_exclusive_group(required=True)
    inputs.add_argument('--snapshot', type=Path)
    inputs.add_argument('--labels', type=Path, help='CSV beside independently labelled stereo recordings')
    parser.add_argument('--runtime-dir', type=Path, help='published win-x64 directory for optional true-audio replay')
    parser.add_argument('--audio-root', type=Path, action='append', default=[], help='permitted audio root, repeatable')
    parser.add_argument('--output', type=Path, help='JSON metrics and per-turn measurements')
    args = parser.parse_args()
    live_data = live_data_directory()
    snapshot = args.snapshot.resolve() if args.snapshot else args.labels.resolve().parent
    if live_data is not None and snapshot.is_relative_to(live_data):
        parser.error('use a copied snapshot outside the installed app profile')
    if args.output:
        args.output = args.output.resolve()
        if (args.snapshot and args.output.is_relative_to(snapshot)) or (live_data and args.output.is_relative_to(live_data)):
            parser.error('write the report outside the snapshot and installed app profile')
        if args.labels and (args.output.suffix.lower() != '.json' or args.output == args.labels.resolve()):
            parser.error('use a separate .json output file')
    if args.labels and not args.runtime_dir:
        parser.error('--labels requires --runtime-dir')
    summary = labelled_replay(args.labels.resolve(), args.runtime_dir.resolve()) if args.labels else snapshot_replay(snapshot, args)
    output = json.dumps(summary, indent=2, ensure_ascii=False) + '\n'
    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(output, encoding='utf-8')
    print(output, end='')


def snapshot_replay(snapshot, args):
    settings = json.loads((snapshot / 'settings.json').read_text(encoding='utf-8-sig'))
    recordings = {row['Id']: row for row in payloads(snapshot, 'recordings')}
    chunks = {row['Id']: row for row in payloads(snapshot, 'chunks')}
    sources = [(row['recording_id'], json.loads(row['payload']))
               for row in read(snapshot, 'agent.db', 'SELECT recording_id,payload FROM sources')]
    folds = meeting_folds(recordings.values(), chunks.values(), sources)
    people = {row['id'] for row in read(snapshot, 'voices.db', 'SELECT id FROM persons')}
    lines = payloads(snapshot, 'utterances')
    annotations = manual_annotations(lines, people)
    samples, rejected = sample_rows(snapshot, settings, people, chunks, folds)
    if not samples:
        raise ValueError('the snapshot has no compatible confirmed diagnostic samples')
    self_id = recorded_self(snapshot)
    grouped = group_rows(samples, lambda row: row['fold'])
    test_keys = {row['lookup']: row['lookup'] for row in samples}
    original_rules = (np.float32(settings.get('VoiceMatchThreshold', .65)), np.float32(settings.get('VoiceMatchMargin', .10)))
    summary = {'model': MODEL, 'reference_n': len(samples), 'reference_meetings': len(grouped),
               'audio_meeting_groups': len(set(folds.values())), 'labelled_profiles': len(people),
               'excluded_reference_samples': rejected, 'self_profile_configured': self_id in people,
               'baseline': evaluate(samples, self_id, grouped, samples, test_keys, automatic=original_rules,
                                    advisory=None, use_clustering=False),
               'cached_cluster_and_advisory': evaluate(samples, self_id, grouped, samples, test_keys),
               'cached_individual_references_experiment': evaluate(samples, self_id, grouped, samples, test_keys,
                                                                  compare_references=True)}
    if args.runtime_dir:
        runtime = args.runtime_dir.resolve()
        by_chunk = group_rows(lines, lambda row: row['ChunkId'])
        with tempfile.TemporaryDirectory(prefix='unmute-voice-eval-') as temp, NativeModels(runtime) as native:
            audio = AudioReplay(runtime, [snapshot, *args.audio_root], Path(temp), recordings, chunks, sources)
            added, added_counts = prepare_enrollment(annotations, chunks, folds, by_chunk, samples, audio, native)
            summary['cached_with_replayed_enrollment'] = evaluate(samples, self_id, grouped, samples + added, test_keys)
            summary['replayed_enrollment'] = added_counts
            replayed, counts = replay_nodes(samples, chunks, by_chunk, folds, audio, native)
            analysis_keys = anchor_scope_keys(samples, by_chunk)
            summary['real_audio_replay'] = evaluate(samples, self_id, replayed, samples + added, analysis_keys)
            summary['real_audio_scope_inventory'] = {**counts, 'references_linked_to_one_raw_speaker': len(analysis_keys)}
            stereo, capture_counts = channel_rows(recordings, annotations, chunks, folds, self_id, audio, native)
            summary['microphone_channel'] = {**capture_counts, **channel_result(stereo, samples + added, self_id, original_rules)}
            summary['audio_inventory'] = audio.inventory
    return summary


if __name__ == '__main__':
    main()
