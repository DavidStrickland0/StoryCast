import unittest
from review_policy import refine_transcript_warnings, narration_review_required


class ReviewPolicyTests(unittest.TestCase):
    def check(self, expected, actual, clears):
        chunk = dict(status='review', verificationMode='transcript', expectedText=expected,
                     transcription=actual, wordErrorRate=.2)
        report = dict(chunks=[chunk])
        self.assertEqual(int(clears), refine_transcript_warnings(report))
        self.assertEqual('pass' if clears else 'review', chunk['status'])
        return report

    def test_exact_spelling_equivalents(self):
        self.check('What a bigshot!', 'What a big shot!', True)
        self.check('[BloodKnight: Go now.]', 'Blood Knight: Go now.', True)
        self.check('[User12: hello]', 'User 12: hello', True)

    def test_meaning_changes_remain_flagged(self):
        for expected, actual in [('[User12: hello]', 'User 112 hello'),
                ('He is a bigshot.', 'He is not a big shot.'), ('Go now.', 'Go now. Go now.'),
                ('Nowhere.', 'Now here.'), ('Pay five dollars.', 'Pay six dollars.'),
                ('A bigshot arrived.', 'A big shot.'), ('I can go.', "I can't go.")]:
            self.check(expected, actual, False)

    def test_failures_and_audio_quality_are_not_relaxed(self):
        for extra in (dict(status='fail'), dict(verificationMode='audio-quality-silence'),
                      dict(audioQuality=dict(maximumSilenceSeconds=2)), dict(unexpectedPhoneticHandles=['bad'])):
            item=dict(status='review', verificationMode='transcript', expectedText='bigshot', transcription='big shot')
            item.update(extra)
            self.assertEqual(0, refine_transcript_warnings(dict(chunks=[item])))

    def test_idempotent_and_preserves_original_evidence(self):
        report = self.check('bigshot', 'big shot', True)
        self.assertEqual(.2, report['chunks'][0]['originalTranscriptReview']['wordErrorRate'])
        self.assertEqual(0, refine_transcript_warnings(report))

    def test_ambience_is_not_a_listener_review_reason(self):
        report=dict(ambienceWarnings=['Cue omitted'])
        verification=dict(chunks=[dict(status='pass')])
        self.assertFalse(narration_review_required(report, verification, dict(status='pass')))
        self.assertTrue(narration_review_required(dict(dialogueReview=dict(reviewRequired=True)), verification, dict(status='pass')))
        self.assertTrue(narration_review_required(report, dict(chunks=[dict(status='review')]), dict(status='pass')))
