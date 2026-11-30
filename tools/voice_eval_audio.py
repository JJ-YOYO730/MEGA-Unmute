"""Read-only audio replay for evaluate-voice.py using the packaged local models."""

import ctypes as c
import hashlib
import os
import struct
import subprocess
import wave
from collections import Counter, defaultdict
from functools import lru_cache
from pathlib import Path

import numpy as np


RATE = 16000
WINDOW = 512
CAMPPLUS = '3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx'
CAMPPLUS_SHA256 = 'f682b514c05d947ee3fa91cd6ec6c5c7543479a128373fa29b1faedccd21fd11'
VAD_SHA256 = '9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6'


def digest(file):
    with file.open('rb') as reader:
        return hashlib.file_digest(reader, 'sha256').hexdigest()


def live_data_directory():
    local = os.environ.get('LOCALAPPDATA')
    return (Path(local) / 'MeetingAudioAgent').resolve() if local else None


def wave_hash(pcm):
    size = pcm.size * 2
    header = struct.pack('<4sI4s4sIHHIIHH4sI', b'RIFF', 36 + size, b'WAVE', b'fmt ', 16,
                         1, 1, RATE, 2 * RATE, 2, 16, b'data', size)
    sha = hashlib.sha256(header)
    sha.update(pcm.astype('<i2', copy=False).tobytes())
    return sha.hexdigest()


def read_channels(file, offset, count):
    with wave.open(str(file), 'rb') as reader:
        if reader.getframerate() != RATE or reader.getsampwidth() != 2 or offset + count > reader.getnframes():
            raise ValueError('decoded audio does not cover the stored chunk clock')
        reader.setpos(offset)
        return np.frombuffer(reader.readframes(count), dtype='<i2').reshape(-1, reader.getnchannels())


def mono_mix(frames):
    left, right = frames.T.astype(np.float64)
    left_energy, right_energy = np.dot(left, left), np.dot(right, right)
    if np.dot(left, right) < -0.998 * np.sqrt(left_energy * right_energy):
        return frames[:, 0 if left_energy >= right_energy else 1]
    return np.trunc((left + right) / 2).astype('<i2')


class AudioReplay:
    """Resolve only approved paths and verify both source and ASR chunk hashes."""

    def __init__(self, runtime, audio_roots, temp, recordings, chunks, sources):
        self.ffmpeg = runtime / 'components' / 'ffmpeg' / 'ffmpeg.exe'
        if not self.ffmpeg.is_file():
            raise ValueError('the runtime directory lacks the packaged FFmpeg')
        self.allowed = [root.resolve() for root in audio_roots]
        self.live_data = live_data_directory()
        self.temp = temp
        self.recordings = recordings
        self.origins = {(chunk['RecordingId'], chunk['Sha256'].lower(), chunk['SampleCount']): chunk
                        for chunk in chunks.values() if not chunk.get('SourceRecordingId')}
        self.sources = defaultdict(list)
        self.inventory = Counter()
        self.cache = {}
        for rid, source in sources:
            if source.get('Sha256') and source.get('Path'):
                self.sources[source['Sha256'].lower()].append(Path(source['Path']))

    def candidates(self, key):
        yield from self.sources[key]
        names = {p.name.casefold() for p in self.sources[key]}
        if not names: return
        for root in self.allowed[1:]:  # Explicit audio roots can hold a relocated archive.
            if self.live_data and (root.is_relative_to(self.live_data) or self.live_data.is_relative_to(root)):
                continue
            for directory, children, files in os.walk(root):
                folder = Path(directory)
                children[:] = [d for d in children if (folder / d).resolve() == folder / d]
                yield from (folder / name for name in files if name.casefold() in names)

    def source(self, recording):
        digest_key = (recording.get('ContentHash') or '').lower()
        if digest_key in self.cache:
            return self.cache[digest_key]
        for candidate in self.candidates(digest_key):
            path = candidate.resolve()
            if not any(path.is_relative_to(root) for root in self.allowed):
                continue
            if self.live_data is not None and path.is_relative_to(self.live_data):
                continue
            if path.is_file() and digest(path) == digest_key:
                self.cache[digest_key] = path
                self.inventory['source_hash_verified'] += 1
                return path
        self.cache[digest_key] = None
        self.inventory['source_unavailable'] += 1
        return None

    def decode(self, source, sha, mono=False):
        output = self.temp / f'{sha}-{int(mono)}.wav'
        if not output.is_file():
            command = [str(self.ffmpeg), '-nostdin', '-hide_banner', '-v', 'error', '-y', '-i', str(source),
                       '-map', '0:a:0', '-vn', '-c:a', 'pcm_s16le', '-ar', str(RATE)]
            if mono:
                command.extend(('-ac', '1'))
            result = subprocess.run([*command, str(output)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                    check=False, timeout=180)
            if result.returncode:
                output.unlink(missing_ok=True)
                raise ValueError('bundled FFmpeg could not decode a verified source file')
        return output

    @lru_cache(maxsize=8)
    def chunk(self, rid, sha, length, offset, channel):
        recording = self.recordings[rid]
        source = self.source(recording)
        if source is None:
            return None, None
        content = recording['ContentHash'].lower()
        try:
            frames = read_channels(self.decode(source, content), offset, length)
            if frames.shape[1] == 1:
                pcm = frames[:, 0]
            elif frames.shape[1] == 2:
                pcm = frames[:, channel - 1] if channel in (1, 2) else mono_mix(frames)
            else:
                pcm = read_channels(self.decode(source, content, mono=True), offset, length)[:, 0]
            if channel == 0 and frames.shape[1] == 2 and wave_hash(pcm) != sha:
                # Older preprocessing let FFmpeg downmix. Accept only the exact stored chunk.
                pcm = read_channels(self.decode(source, content, mono=True), offset, length)[:, 0]
        except (OSError, ValueError, wave.Error, subprocess.TimeoutExpired):
            self.inventory['decode_failed'] += 1
            return None, None
        if wave_hash(pcm) != sha:
            self.inventory['chunk_hash_mismatch'] += 1
            return None, None
        self.inventory['chunk_hash_verified'] += 1
        return pcm, frames

    def read(self, chunk):
        sha = chunk['Sha256'].lower()
        length = chunk['SampleCount']
        if source_id := chunk.get('SourceRecordingId'):
            physical = self.origins.get((source_id, sha, length))
            if physical is None:
                self.inventory['processed_part_origin_unavailable'] += 1
                return None, None
            chunk = physical
        if chunk['SampleRate'] != RATE or length < 1:
            self.inventory['sample_rate_or_duration_unsupported'] += 1
            return None, None
        return self.chunk(chunk['RecordingId'], sha, length, chunk['StartSample'], chunk.get('Channel', 0))


def select_voice(pcm, ranges, minimum_ms):
    """Match the application's 16 kHz PCM range and quality rules."""
    segments = []
    remaining = RATE * 60
    for start, end in ranges[:256]:
        piece = pcm[start * 16:min(end * 16, start * 16 + remaining)]
        segments.append(piece)
        remaining -= piece.size
        if remaining == 0:
            break
    if RATE * 60 - remaining < minimum_ms * 16 or not segments:
        return None
    selected = np.concatenate(segments)
    waveform = selected.astype(np.float32) / 32768
    power = np.square(waveform.astype(np.float64))
    if np.mean(power) < 0.005**2:
        return None
    frames = power[:(power.size // 320) * 320].reshape(-1, 320)
    if np.count_nonzero(np.mean(frames, axis=1) >= 0.01**2) * 20 < 1500:
        return None
    if np.count_nonzero(np.abs(selected.astype(np.int32)) >= 32760) / selected.size > 0.05:
        return None
    sign = np.sign(selected)
    if np.count_nonzero(sign[1:] != sign[:-1]) / selected.size > 0.48:
        return None
    return waveform


class SpeakerConfig(c.Structure):
    _fields_ = [('model', c.c_char_p), ('threads', c.c_int32), ('debug', c.c_int32), ('provider', c.c_char_p)]


class VadModel(c.Structure):
    _fields_ = [('model', c.c_char_p), ('threshold', c.c_float), ('min_silence', c.c_float),
                ('min_speech', c.c_float), ('window', c.c_int32), ('max_speech', c.c_float)]


class VadConfig(c.Structure):
    _fields_ = [('silero', VadModel), ('rate', c.c_int32), ('threads', c.c_int32),
                ('provider', c.c_char_p), ('debug', c.c_int32), ('ten_vad', VadModel)]


class SpeechSegment(c.Structure):
    _fields_ = [('start', c.c_int64), ('samples', c.POINTER(c.c_float)), ('length', c.c_int32)]


class NativeModels:
    """sherpa-onnx 2.0.1 CPU inference with the same models and settings as Unmute."""

    def __init__(self, runtime):
        model = runtime / 'assets' / 'models' / CAMPPLUS
        vad = model.with_name('silero_vad.onnx')
        if not all(file.is_file() and digest(file) == sha for file, sha in
                   ((model, CAMPPLUS_SHA256), (vad, VAD_SHA256))):
            raise ValueError('packaged speaker or VAD model failed SHA-256 verification')
        self.vad_model = str(vad).encode('utf-8')
        with os.add_dll_directory(str(runtime)):
            self.dll = c.CDLL(str(runtime / 'sherpa-onnx-c-api.dll'))
        handle, i32, floats, f32 = c.c_void_p, c.c_int32, c.POINTER(c.c_float), c.c_float

        def bind(name, result, *arguments):
            function = getattr(self.dll, 'SherpaOnnx' + name)
            function.restype, function.argtypes = result, arguments
            return function

        create = bind('CreateSpeakerEmbeddingExtractor', handle, c.POINTER(SpeakerConfig))
        self.destroy = bind('DestroySpeakerEmbeddingExtractor', None, handle)
        self.dim = bind('SpeakerEmbeddingExtractorDim', i32, handle)
        self.stream = bind('SpeakerEmbeddingExtractorCreateStream', handle, handle)
        self.end_stream = bind('DestroyOnlineStream', None, handle)
        self.accept = bind('OnlineStreamAcceptWaveform', None, handle, i32, floats, i32)
        self.finish = bind('OnlineStreamInputFinished', None, handle)
        self.ready = bind('SpeakerEmbeddingExtractorIsReady', i32, handle, handle)
        self.compute = bind('SpeakerEmbeddingExtractorComputeEmbedding', floats, handle, handle)
        self.end_embedding = bind('SpeakerEmbeddingExtractorDestroyEmbedding', None, floats)
        self.create_vad = bind('CreateVoiceActivityDetector', handle, c.POINTER(VadConfig), f32)
        self.end_vad = bind('DestroyVoiceActivityDetector', None, handle)
        self.vad_accept = bind('VoiceActivityDetectorAcceptWaveform', None, handle, floats, i32)
        self.vad_flush = bind('VoiceActivityDetectorFlush', None, handle)
        self.vad_empty = bind('VoiceActivityDetectorEmpty', i32, handle)
        self.vad_front = bind('VoiceActivityDetectorFront', c.POINTER(SpeechSegment), handle)
        self.vad_pop = bind('VoiceActivityDetectorPop', None, handle)
        self.end_segment = bind('DestroySpeechSegment', None, c.POINTER(SpeechSegment))
        config = SpeakerConfig(str(model).encode('utf-8'), 2, 0, b'cpu')
        self.extractor = create(c.byref(config))
        if not self.extractor:
            raise ValueError('packaged speaker extractor could not initialize')

    def __enter__(self):
        return self

    def __exit__(self, *unused):
        self.destroy(self.extractor)

    def embedding(self, waveform):
        if waveform is None:
            return None
        stream = self.stream(self.extractor)
        if not stream:
            raise ValueError('could not create a speaker analysis stream')
        try:
            self.accept(stream, RATE, waveform.ctypes.data_as(c.POINTER(c.c_float)), waveform.size)
            self.finish(stream)
            if not self.ready(self.extractor, stream):
                return None
            pointer = self.compute(self.extractor, stream)
            if not pointer:
                return None
            try:
                return np.ctypeslib.as_array(pointer, shape=(self.dim(self.extractor),)).copy()
            finally:
                self.end_embedding(pointer)
        finally:
            self.end_stream(stream)

    def speech(self, pcm):
        config = VadConfig(VadModel(self.vad_model, 0.5, 0.25, 0.20, WINDOW, 20),
                           RATE, 1, b'cpu', 0, VadModel())
        detector = self.create_vad(c.byref(config), 30)
        if not detector:
            raise ValueError('packaged speech detector could not initialize')
        regions = []

        def drain():
            while not self.vad_empty(detector):
                pointer = self.vad_front(detector)
                if not pointer:
                    raise ValueError('speech detector returned a missing segment')
                try:
                    segment = pointer.contents
                    regions.append((segment.start, segment.start + segment.length))
                finally:
                    self.end_segment(pointer)
                    self.vad_pop(detector)

        try:
            data = np.zeros(((pcm.size + WINDOW - 1) // WINDOW) * WINDOW, dtype=np.float32)
            data[:pcm.size] = pcm.astype(np.float32) / 32768
            for i in range(0, data.size, WINDOW):
                block = data[i:i + WINDOW]
                self.vad_accept(detector, block.ctypes.data_as(c.POINTER(c.c_float)), WINDOW)
                drain()
            self.vad_flush(detector)
            drain()
            return regions
        finally:
            self.end_vad(detector)
