"""Reporting-only refinements: never synthesize, transcribe, or retry audio."""
import re
from pronunciations import canonicalize_transcription
from spoken_text import normalize_spoken_text, currency_amounts
from verify_voice_library import normalize_words


def comparison_words(text, expected, pronunciations):
    text = canonicalize_transcription(text, pronunciations)
    # Only labels explicitly present in chat markup may ignore handle spacing.
    handles = set(re.findall(r'\[([A-Za-z][A-Za-z0-9_]*)(?=:|\s+(?:has|gifted|joined|left)\b)', expected))
    for handle in sorted(handles, key=len, reverse=True):
        compact = handle.replace('_', '')
        pattern = r'(?<!\w)' + r'[\W_]*'.join(re.escape(c) for c in compact) + r'(?!\w)'
        text = re.sub(pattern, lambda m: compact, text, flags=re.IGNORECASE)
    words = normalize_words(normalize_spoken_text(text))
    # Deliberately narrow: joining arbitrary words can change their meaning.
    return [part for word in words for part in {'bigshot': ('big', 'shot'),
                                               'bigshots': ('big', 'shots')}.get(word, (word,))]


def refine_transcript_warnings(verification, pronunciations=()):
    changed = 0
    for item in verification.get('chunks', verification.get('segments', [])):
        if (item.get('status') != 'review' or item.get('verificationMode') != 'transcript'
                or item.get('unexpectedPhoneticHandles')):
            continue
        expected, actual = item.get('expectedText'), item.get('transcription')
        if not isinstance(expected, str) or not isinstance(actual, str):
            continue
        quality = item.get('audioQuality', {})
        if (quality.get('maximumSilenceSeconds', 0) > 1.5 or
                quality.get('leadingSilenceSeconds', 0) > .6 or quality.get('trailingSilenceSeconds', 0) > .6):
            continue
        if currency_amounts(expected) != currency_amounts(actual):
            continue
        left = comparison_words(expected, expected, pronunciations)
        right = comparison_words(actual, expected, pronunciations)
        if not left or left != right:
            continue
        item['originalTranscriptReview'] = {key: item.get(key) for key in
            ('status', 'verificationMode', 'wordErrorRate', 'editDistance', 'expectedWordCount', 'transcribedWordCount')}
        item.update(status='pass', verificationMode='transcript-equivalent-spelling', wordErrorRate=0,
                    editDistance=0, expectedWordCount=len(left), transcribedWordCount=len(right))
        changed += 1
    if changed and 'chunks' in verification:
        indexed = {(c.get('segmentIndex'), c.get('chunkIndex')): c for c in verification['chunks']}
        for segment in verification.get('segments', []):
            chunks = segment.get('chunks', [])
            for chunk in chunks:
                updated = indexed.get((segment.get('segmentIndex'), chunk.get('chunkIndex')))
                if updated and updated.get('originalTranscriptReview'):
                    chunk.update(updated)
            if chunks and segment.get('status') == 'review' and all(c.get('status') == 'pass' for c in chunks):
                segment['status'] = 'pass'
                segment['verificationMode'] = 'transcript-equivalent-spelling'
        verification['summary'] = dict(total=len(verification['chunks']),
            passed=sum(c.get('status') == 'pass' for c in verification['chunks']),
            review=sum(c.get('status') == 'review' for c in verification['chunks']),
            failed=sum(c.get('status') == 'fail' for c in verification['chunks']))
    return changed


def narration_review_required(report, verification, mastered):
    items = verification.get('chunks', verification.get('segments', []))
    return (mastered.get('status') != 'pass' or not items or
            any(item.get('status') != 'pass' for item in items) or
            bool(report.get('dialogueReview', {}).get('reviewRequired')))
