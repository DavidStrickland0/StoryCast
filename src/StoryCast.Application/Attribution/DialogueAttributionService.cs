using System.Text.Json;
using System.Text.RegularExpressions;
using StoryCast.Application.TextGeneration;
using StoryCast.Domain.Characters;
using StoryCast.Domain.Production;

namespace StoryCast.Application.Attribution;

/// <summary>
/// Uses schema-constrained generation to attribute dialogue speakers.
/// </summary>
public sealed class DialogueAttributionService
    : IDialogueAttributionService
{
    private const int MaximumBatchSize = 8;
    private const int MaximumAttempts = 3;

    private const string SystemPrompt =
        """
        Attribute audiobook dialogue using the chapter and character registry.
        Assign only the requested indexes, each once. Use only registry IDs.
        Infer speakers from dialogue tags, actions, roles, names, pronouns, and
        exchanges. A tag after a quote applies within its source paragraph.
        Names addressed inside quotes generally identify the listener.

        A single newline is enough to separate dialogue turns. In an established
        two-person exchange, successive quoted paragraphs normally alternate speakers.
        Do not alternate mechanically. A wrapped quote is one turn. Action beats
        can split a continuing speech without changing the speaker. Use evidence
        before and after each turn. Reestablish participants on scene changes,
        introductions, interruptions, entrances, or exits. Lower confidence
        when evidence is ambiguous rather than defaulting to the previous speaker.

        Attribute quoted system, android, textbox, and chat speech to the established
        entity, including when it speaks through a different body. Distinguish
        separate entities. Bracketed subtitles or editorial notes use the narrator ID.
        A comparison or description is not evidence of a new speaker.

        Confidence: .95–1 for explicit tags, .80–.94 for strong context,
        .60–.79 for probable assignments, below .60 for material ambiguity.
        Give concise audible acting directions (80 characters max) grounded in
        the scene. Distinguish volume from emotion and mentioned actions from
        performed actions. Keep speaker identity independent of delivery.
        Cite the decisive tag, action, or turn cue in one short phrase. Omit
        plot summaries and restatements. Verify that the ID matches the speaker
        named in that rationale. Return only schema JSON.

        """;

    private static readonly JsonSerializerOptions SerializerOptions =
        new()
        {
            PropertyNameCaseInsensitive = true
        };

    private static readonly JsonSerializerOptions PromptSerializerOptions =
        new()
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

    private readonly IStructuredTextGenerator generator;
    private readonly bool allowReview;
    private readonly string? squareBracketSpeakerId;
    private readonly IReadOnlyList<DialogueConvention> conventions;

    /// <summary>
    /// Initializes a dialogue-attribution service.
    /// </summary>
    /// <param name="generator">
    /// The schema-constrained text generator.
    /// </param>
    /// <param name="allowReview">Produces provisional assignments for review after invalid model responses exhaust retries.</param>
    /// <param name="squareBracketSpeakerId">Optional book rule assigning all bracketed dialogue to this registry identity.</param>
    /// <param name="conventions">Book-specific delimiter and speaker rules, applied before model inference.</param>
    public DialogueAttributionService(
        IStructuredTextGenerator generator,
        bool allowReview = false,
        string? squareBracketSpeakerId = null,
        IReadOnlyList<DialogueConvention>? conventions = null)
    {
        this.generator =
            generator ??
            throw new ArgumentNullException(nameof(generator));
        this.allowReview = allowReview;
        this.squareBracketSpeakerId = squareBracketSpeakerId;
        this.conventions = conventions ?? [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DialogueAssignment>> AttributeAsync(
        ChapterProductionScript script,
        CharacterRegistry registry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(registry);
        cancellationToken.ThrowIfCancellationRequested();

        var fixedRules = conventions.Where(rule => rule.SpeakerId is not null).ToList();
        if (squareBracketSpeakerId is not null && !fixedRules.Any(rule => rule.Open == '['))
            fixedRules.Add(new DialogueConvention { Open = '[', Close = ']', SpeakerId = squareBracketSpeakerId });
        foreach (var rule in fixedRules)
        {
            if (!registry.Characters.Any(character => character.Id.Equals(rule.SpeakerId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Configured dialogue speaker '{rule.SpeakerId}' is not in the character registry.");
            foreach (var mapping in rule.SpeakerIdsByLabel)
                if (!registry.Characters.Any(character => character.Id.Equals(mapping.Value, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"Configured speaker label '{mapping.Key}' maps to unknown character '{mapping.Value}'.");
        }
        DialogueConvention? FixedRule(ProductionSegment segment)
        {
            var value = segment.SourceText.Trim();
            return fixedRules.FirstOrDefault(rule => value.StartsWith(rule.Open) && value.EndsWith(rule.Close));
        }

        string FixedSpeaker(ProductionSegment segment)
        {
            var rule = FixedRule(segment)!;
            var defaultSpeaker = registry.Characters.Single(character => character.Id.Equals(rule.SpeakerId, StringComparison.OrdinalIgnoreCase)).Id;
            if (!rule.SpeakerLabelsOverride) return defaultSpeaker;
            var content = segment.SourceText.Trim()[1..^1];
            var label = Regex.Match(content, @"^\s*(?<label>[^:\r\n]{1,150}):\s*");
            if (!label.Success) return defaultSpeaker;
            var fullName = label.Groups["label"].Value.Trim();
            var name = Regex.Replace(fullName, @"\s*\([^()]*\)\s*$", "").Trim();
            var mapped = rule.SpeakerIdsByLabel.FirstOrDefault(entry => entry.Key.Equals(fullName, StringComparison.OrdinalIgnoreCase));
            if (mapped.Key is null)
                mapped = rule.SpeakerIdsByLabel.FirstOrDefault(entry => entry.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (mapped.Key is not null)
                return registry.Characters.Single(character => character.Id.Equals(mapped.Value, StringComparison.OrdinalIgnoreCase)).Id;
            bool Matches(CharacterProfile character) => character.Id.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                character.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                character.Aliases.Any(alias => alias.Equals(name, StringComparison.OrdinalIgnoreCase));
            var candidates = registry.Characters.Where(Matches).ToArray();
            // A colon alone can introduce a system field, e.g. "Genetic match
            // score: 53%". A name in the registry or an explicit origin label
            // establishes a named participant in this book's convention.
            if (candidates.Length == 0 && name == fullName) return defaultSpeaker;
            if (candidates.Length > 1)
            {
                var local = candidates.Where(character => character.Id.StartsWith(script.ChapterId + "-", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (local.Length == 1) candidates = local;
            }
            if (candidates.Length != 1)
                throw new InvalidDataException($"Bracketed speaker label '{fullName}' has {candidates.Length} matching registry identities. Resolve character discovery for this named speaker; it cannot use the default android voice.");
            return candidates[0].Id;
        }

        if (squareBracketSpeakerId is not null && !registry.Characters.Any(character =>
                character.Id.Equals(squareBracketSpeakerId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"Configured squareBracketSpeakerId '{squareBracketSpeakerId}' is not in the character registry.");
        }

        var fixedAssignments = script.Segments
            .Where(segment => segment.Kind == SegmentKind.Dialogue && FixedRule(segment) is not null)
            .Select(segment => new DialogueAssignment
            {
                SegmentIndex = segment.Index,
                SpeakerId = FixedSpeaker(segment),
                Confidence = 1m,
                Delivery = "",
                Rationale = "Assigned by the book's explicit dialogue convention."
            }).ToArray();
        var fixedIndexes = fixedAssignments.Select(assignment => assignment.SegmentIndex).ToHashSet();
        var dialogueSegments = script.Segments
            .Where(segment => segment.Kind == SegmentKind.Dialogue)
            .Where(segment => !fixedIndexes.Contains(segment.Index))
            .ToArray();

        if (dialogueSegments.Length == 0)
        {
            return fixedAssignments;
        }

        if (registry.Characters.Count == 0)
        {
            throw new InvalidDataException(
                $"Chapter '{script.ChapterId}' contains dialogue but the " +
                "character registry is empty.");
        }

        var characterContext = registry.Characters.Select(
            character => new
            {
                character.Id,
                character.DisplayName,
                character.Aliases,
                character.Description,
                character.VoiceTraits,
                character.VoicePresentation,
                Importance = character.Importance.ToString(),
                character.IsNarrator
            });

        var segmentContext = script.Segments.Select(segment =>
            new object?[] { segment.Kind == SegmentKind.Dialogue ? segment.Index : null, segment.SourceText });

        var userPrompt =
            $"""
            Character registry:
            {JsonSerializer.Serialize(characterContext, PromptSerializerOptions)}

            Ordered chapter segments as [dialogue index or null for narration, source text]:
            {JsonSerializer.Serialize(segmentContext, PromptSerializerOptions)}
            """;

        var characterIds = registry.Characters.Select(character => character.Id).ToArray();
        var paragraphs = dialogueSegments.ToDictionary(segment => segment.Index, segment => SourceParagraph(script.SourceText, segment.SourceStart));
        var batches = CreateBatches(dialogueSegments, script.SourceText);
        var assignments = new List<DialogueAssignment>(fixedAssignments);
        for (var batchIndex = 0; batchIndex < batches.Length; batchIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = batches[batchIndex];
            var indexes = batch.Select(segment => segment.Index).ToArray();
            var paragraphEvidence = batch
                .GroupBy(segment => ParagraphStart(script.SourceText, segment.SourceStart))
                .Select(group => new
                {
                    Indexes = group.Select(segment => segment.Index),
                    Paragraph = paragraphs[group.First().Index]
                });
            var lineEvidence = batch
                .Where(segment => paragraphs[segment.Index].Contains('\n'))
                .Select(segment => new
                {
                    segment.Index,
                    Line = SourceLine(script.SourceText, segment.SourceStart),
                    BeginsQuotedLine = BeginsQuotedLine(script.SourceText, segment.SourceStart)
                });
            var batchPrompt = $"""
                {userPrompt}

                Assign ONLY these dialogue indexes in this batch:
                {string.Join(", ", indexes)}

                Exact source paragraphs for the requested turns (dialogue tags
                here belong to their own paragraph, not the next turn):
                {JsonSerializer.Serialize(paragraphEvidence, PromptSerializerOptions)}

                Physical source lines for requested quotes in multiline paragraphs (preserve single-newline
                turn boundaries even when several turns share one paragraph):
                {JsonSerializer.Serialize(lineEvidence, PromptSerializerOptions)}

                Return exactly {indexes.Length} assignments. The full ordered chapter above
                is context for speaker identity and conversational continuity. Do not
                return assignments for any other segment.
                """;
            var label = $"Chapter {script.ChapterId}, batch {batchIndex + 1} of {batches.Length}";
            assignments.AddRange(await AttributeBatchAsync(
                batchPrompt, indexes, characterIds, registry.Characters, paragraphs, label, cancellationToken));
            Console.WriteLine($"Dialogue attribution: {label} complete ({assignments.Count}/{dialogueSegments.Length} lines).");
        }

        return assignments.OrderBy(assignment => assignment.SegmentIndex).ToArray();
    }

    private static ProductionSegment[][] CreateBatches(
        ProductionSegment[] dialogueSegments,
        string sourceText)
    {
        var batches = new List<ProductionSegment[]>();
        var pending = new List<ProductionSegment>();
        // Keep an introduction or a speech interrupted by action beats in one
        // request where possible. Use offsets, not paragraph text: repeated
        // identical replies in different paragraphs are distinct turns.
        foreach (var paragraph in dialogueSegments.GroupBy(segment =>
                     ParagraphStart(sourceText, segment.SourceStart)))
        {
            foreach (var chunk in paragraph.Chunk(MaximumBatchSize))
            {
                if (pending.Count + chunk.Length > MaximumBatchSize)
                {
                    batches.Add(pending.ToArray());
                    pending.Clear();
                }

                pending.AddRange(chunk);
            }
        }

        if (pending.Count > 0)
        {
            batches.Add(pending.ToArray());
        }

        return batches.ToArray();
    }

    private static int ParagraphStart(string text, int offset)
    {
        var position = Math.Clamp(offset, 0, Math.Max(0, text.Length - 1));
        var previous = text.LastIndexOf("\n\n", position, StringComparison.Ordinal);
        return previous < 0 ? 0 : previous + 2;
    }

    private static string SourceLine(string text, int offset)
    {
        var previous = offset == 0 ? -1 : text.LastIndexOf('\n', offset - 1);
        var next = text.IndexOf('\n', offset);
        return text[(previous + 1)..(next < 0 ? text.Length : next)].TrimEnd('\r');
    }

    private static bool BeginsQuotedLine(string text, int offset)
    {
        var previous = offset == 0 ? -1 : text.LastIndexOf('\n', offset - 1);
        return string.IsNullOrWhiteSpace(text[(previous + 1)..offset]);
    }

    private static string SourceParagraph(string text, int offset)
    {
        var position = Math.Clamp(offset, 0, Math.Max(0, text.Length - 1));
        var start = ParagraphStart(text, offset);
        var next = text.IndexOf("\n\n", position, StringComparison.Ordinal);
        var end = next < 0 ? text.Length : next;
        return text[start..end];
    }

    private async Task<IReadOnlyList<DialogueAssignment>> AttributeBatchAsync(
        string userPrompt,
        IReadOnlyList<int> indexes,
        IReadOnlyList<string> characterIds,
        IReadOnlyList<CharacterProfile> characters,
        IReadOnlyDictionary<int, string> paragraphs,
        string label,
        CancellationToken cancellationToken)
    {
        var schema = CreateResponseSchema(indexes, characterIds);
        Exception? finalFailure = null;
        for (var attempt = 1; attempt <= MaximumAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Console.WriteLine($"Dialogue attribution: {label}, attempt {attempt} of {MaximumAttempts}...");
            var attemptPrompt = finalFailure is null ? userPrompt : $"""
                {userPrompt}

                The previous response was rejected: {finalFailure.Message}
                Return a complete corrected JSON document for this batch only.
                Do not repeat, omit, or invent segment indexes. Keep rationales brief.
                """;
            var responseText = await generator.GenerateAsync(
                SystemPrompt, attemptPrompt, schema, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var response = JsonSerializer.Deserialize<DialogueAttributionResponse>(
                    responseText, SerializerOptions)
                    ?? throw new InvalidDataException("Dialogue attribution returned an empty document.");
                var validated = ValidateBatch(response, indexes, characterIds);
                foreach (var assignment in validated)
                {
                    ValidateSpeakerEvidence(assignment, characters);
                    var citation = Regex.Match(assignment.Rationale, "dialogue tag\\s+['\"](?<tag>[^'\"]+)['\"]", RegexOptions.IgnoreCase);
                    var claimsDirectTag = assignment.Confidence >= 0.95m || Regex.IsMatch(assignment.Rationale, "\\b(?:directly|explicitly|explicit|direct)\\b", RegexOptions.IgnoreCase);
                    var citedText = citation.Groups["tag"].Value.TrimEnd('.', '\u2026').Trim();
                    if (citation.Success && claimsDirectTag && (citedText.Length == 0 || !paragraphs[assignment.SegmentIndex].Contains(citedText, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidDataException($"Segment {assignment.SegmentIndex} cites dialogue tag '{citation.Groups["tag"].Value}' outside its source paragraph. Reconsider the speaker using this turn's paragraph and conversational context; do not borrow a preceding turn's tag.");
                    }
                }

                return validated;
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException)
            {
                finalFailure = exception;
                Console.WriteLine($"Dialogue attribution: {label}, attempt {attempt} rejected: {exception.Message}");
            }
        }

        if (allowReview)
        {
            var fallback = characterIds.FirstOrDefault(id => id.Equals("narrator", StringComparison.OrdinalIgnoreCase))
                ?? characterIds[0];
            return indexes.Select(index => new DialogueAssignment
            {
                SegmentIndex = index, SpeakerId = fallback, Confidence = 0m, Delivery = "",
                Rationale = "Attribution unresolved after bounded retries; provisional voice for review."
            }).ToArray();
        }

        throw new InvalidDataException(
            $"Dialogue attribution remained invalid after {MaximumAttempts} attempts " +
            $"for {label}, indexes {string.Join(", ", indexes)}. Final failure: {finalFailure?.Message}",
            finalFailure);
    }

    private static void ValidateSpeakerEvidence(
        DialogueAssignment assignment,
        IReadOnlyList<CharacterProfile> characters)
    {
        // Only inspect explicit speaker claims. Merely mentioning a listener,
        // or quoting an earlier turn's tag, is not a speaker identification.
        var names = characters.SelectMany(character => character.Aliases
                .Append(character.DisplayName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => new { Name = name.Trim(), character.Id }))
            .GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var group in names)
        {
            var ids = group.Select(entry => entry.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (ids.Length != 1 || ids[0].Equals(assignment.SpeakerId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = Regex.Escape(group.Key);
            var pattern = $@"(?:^|[.!?]\s+)(?:(?:Continuation of\s+){name}['’]s\s+(?:response|reply|statement|speech|explanation|dialogue)\b|(?:The\s+)?speaker is\s+{name}(?=\s|[.,;:]|$)|Dialogue (?:belongs to|is attributed to|is assigned to)\s+{name}(?=\s|[.,;:]|$)|{name}\s+(?:is identified\b|introduces (?:himself|herself|themselves)\b|says\b|speaks\b|asks\b|replies\b|answers\b)|Narration describes\s+{name}\s+speaking\b)";
            if (Regex.IsMatch(assignment.Rationale, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                throw new InvalidDataException(
                    $"Segment {assignment.SegmentIndex} assigns speakerId '{assignment.SpeakerId}' " +
                    $"but its rationale identifies '{group.Key}' (registry ID '{ids[0]}') as the speaker. " +
                    "Reconsider this turn and return a speakerId and rationale that agree with the source evidence.");
            }
        }
    }

    private static IReadOnlyList<DialogueAssignment> ValidateBatch(
        DialogueAttributionResponse response,
        IReadOnlyList<int> expectedIndexes,
        IReadOnlyList<string> characterIds)
    {
        if (response.Assignments is null || response.Assignments.Any(assignment => assignment is null))
        {
            throw new InvalidDataException("Dialogue attribution returned null assignments.");
        }

        var returnedIndexes = response.Assignments.Select(assignment => assignment.SegmentIndex).ToArray();
        if (returnedIndexes.Length != expectedIndexes.Count ||
            returnedIndexes.Distinct().Count() != returnedIndexes.Length ||
            !returnedIndexes.ToHashSet().SetEquals(expectedIndexes))
        {
            throw new InvalidDataException(
                $"Expected each index exactly once: {string.Join(", ", expectedIndexes)}. " +
                $"Received: {string.Join(", ", returnedIndexes)}.");
        }

        foreach (var assignment in response.Assignments)
        {
            if (!characterIds.Contains(assignment.SpeakerId, StringComparer.OrdinalIgnoreCase) ||
                assignment.Confidence < 0 || assignment.Confidence > 1 ||
                assignment.Delivery is null || assignment.Rationale is null ||
                assignment.Delivery.Length > 80 || assignment.Rationale.Length > 300)
            {
                throw new InvalidDataException(
                    $"Invalid speaker, confidence, delivery, or rationale for segment {assignment.SegmentIndex}.");
            }
        }

        return response.Assignments.OrderBy(assignment => assignment.SegmentIndex)
            .Select(assignment => new DialogueAssignment
            {
                SegmentIndex = assignment.SegmentIndex,
                SpeakerId = assignment.SpeakerId,
                Confidence = assignment.Confidence,
                Delivery = assignment.Delivery.Trim(),
                Rationale = assignment.Rationale.Trim()
            }).ToArray();
    }

    private static JsonElement CreateResponseSchema(
        IReadOnlyList<int> dialogueIndexes,
        IReadOnlyList<string> characterIds)
    {
        return JsonSerializer.SerializeToElement(
            new
            {
                type = "object",
                additionalProperties = false,
                properties = new
                {
                    assignments = new
                    {
                        type = "array",
                        minItems = dialogueIndexes.Count,
                        maxItems = dialogueIndexes.Count,
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            properties = new
                            {
                                segmentIndex = new
                                {
                                    type = "integer",
                                    @enum = dialogueIndexes
                                },
                                speakerId = new
                                {
                                    type = "string",
                                    @enum = characterIds
                                },
                                confidence = new
                                {
                                    type = "number",
                                    minimum = 0,
                                    maximum = 1
                                },
                                delivery = new
                                {
                                    type = "string",
                                    maxLength = 80
                                },
                                rationale = new
                                {
                                    type = "string",
                                    maxLength = 300
                                }
                            },
                            required = new[]
                            {
                                "segmentIndex",
                                "speakerId",
                                "confidence",
                                "delivery",
                                "rationale"
                            }
                        }
                    }
                },
                required = new[]
                {
                    "assignments"
                }
            });
    }

    private sealed class DialogueAttributionResponse
    {
        public IReadOnlyList<DialogueAssignmentResponse>
            Assignments
        { get; init; } = [];
    }

    private sealed class DialogueAssignmentResponse
    {
        public int SegmentIndex { get; init; }

        public string SpeakerId { get; init; } = string.Empty;

        public decimal Confidence { get; init; }

        public string Delivery { get; init; } = string.Empty;

        public string Rationale { get; init; } = string.Empty;
    }
}
