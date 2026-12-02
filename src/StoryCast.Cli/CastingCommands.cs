using StoryCast.Application.Casting;
using StoryCast.Application.Voices;
using StoryCast.Infrastructure.Books;
using StoryCast.Infrastructure.Casting;
using StoryCast.Infrastructure.Characters;
using StoryCast.Infrastructure.Voices;
using StoryCast.Ollama;
using StoryCast.Infrastructure.Production;
using StoryCast.Application.Preparation;
using StoryCast.Application.Attribution;
using StoryCast.Application.TextGeneration;
using StoryCast.Domain.Books;
using StoryCast.Domain.Characters;
using StoryCast.Domain.Production;
using System.Text.Json;

internal static class CastingCommands
{
    public static async Task<int> AssignAsync(string[] args)
    {
        if (args.Length == 0 ||
            args[0].StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine(
                "Automatic casting requires a book directory.");

            return 1;
        }

        var bookPath = args[0];

        try
        {
            var model =
                GetOptionValue(args, "--model") ??
                Environment.GetEnvironmentVariable(
                    "STORYCAST_OLLAMA_MODEL") ??
                throw new ArgumentException(
                    "Specify --model or set STORYCAST_OLLAMA_MODEL.");

            var libraryPath =
                GetOptionValue(args, "--library") ??
                AudioGenerationSettings.String(bookPath, "voiceLibraryPath") ??
                Path.Combine(
                    Directory.GetCurrentDirectory(),
                    "voices");

            var ollamaUrl =
                GetOptionValue(args, "--ollama-url") ??
                "http://localhost:11434/";

            if (!ollamaUrl.EndsWith(
                    "/",
                    StringComparison.Ordinal))
            {
                ollamaUrl += "/";
            }

            return await ExecuteAsync(
                bookPath,
                libraryPath,
                model,
                ollamaUrl,
                GetOptionValue(args, "--chapter"),
                AudioGenerationSettings.AutoVoices(bookPath, args),
                GetOptionValue(args, "--voiceforge") ?? AudioGenerationSettings.VoiceForgeRoot(bookPath),
                GetOptionValue(args, "--voiceforge-image") ?? AudioGenerationSettings.String(bookPath, "voiceForgeImage") ?? "voiceforge-design:dev",
                GetOptionValue(args, "--worker-image") ?? "storycast-worker:dev",
                GetOptionValue(args, "--whisper-model") ?? "small.en",
                args.Contains("--character-continuity", StringComparer.OrdinalIgnoreCase),
                args.Contains("--presentation-review-only", StringComparer.OrdinalIgnoreCase));
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static async Task<int> ExecuteAsync(
        string bookPath,
        string libraryPath,
        string model,
        string ollamaUrl,
        string? chapterId, bool autoVoices, string voiceForge, string voiceForgeImage, string workerImage, string whisper,
        bool characterContinuity, bool presentationReviewOnly)
    {
        try
        {
            var bookLoader =
                new FileSystemBookProjectLoader();

            var book = await bookLoader.LoadAsync(
                bookPath);

            using var httpClient = new HttpClient
            {
                BaseAddress = new Uri(
                    ollamaUrl,
                    UriKind.Absolute),

                Timeout = TimeSpan.FromMinutes(30)
            };

            var generator =
                new OllamaStructuredTextGenerator(
                    httpClient,
                    model);

            var validator =
                new CastingAssignmentValidator();

            IVoiceLibrary voiceLibrary =
                new FileSystemVoiceLibrary();

            IVerifiedVoiceLibrary verifiedVoiceLibrary =
                new FileSystemVerifiedVoiceLibrary(
                    voiceLibrary,
                    allowUnverifiedEntries: true);

            var workflow = new CastingWorkflow(
                new FileSystemCharacterRegistryStore(),
                verifiedVoiceLibrary,
                new AutomaticCastingService(
                    generator,
                    validator),
                validator,
                new FileSystemCastingPlanStore());

            Console.WriteLine($"Book:          {book.Title}");
            Console.WriteLine($"Book ID:       {book.Id}");
            Console.WriteLine(
                $"Voice library: {Path.GetFullPath(libraryPath)}");
            Console.WriteLine($"Model:         {model}");
            Console.WriteLine($"Ollama:        {ollamaUrl}");
            Console.WriteLine();
            Console.WriteLine("Assigning voices...");

            VoiceUsageContext? usage = null;
            IReadOnlySet<string>? requiredSpeakers = null;
            if (chapterId is not null)
            {
                var artifact = await new FileSystemProductionScriptStore().LoadAsync(book, chapterId)
                    ?? throw new InvalidDataException("Attribute the current chapter before casting.");
                var chapter = book.Manuscript.Chapters.Single(chapter => chapter.Id == chapterId);
                if (!string.Equals(artifact.SourceSha256, new ChapterTextPreparer().Prepare(chapter).SourceSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Current chapter attribution is stale; repeat attribution before casting.");
                if (characterContinuity)
                    artifact = await ReviewSpeakingCharactersAsync(book, artifact, generator);
                if (presentationReviewOnly)
                    return 0;
                requiredSpeakers = artifact.Script.Segments.Select(segment => segment.SpeakerId).Append("narrator").ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            await VoiceForgeProvisioning.EnsureAsync(book, libraryPath, verifiedVoiceLibrary, requiredSpeakers, chapterId,
                Path.Combine(voiceForge, "generate_candidate.py"), voiceForgeImage, workerImage, whisper, ollamaUrl, model, autoVoices,
                characterContinuity);
            if (chapterId is not null)
            {
                usage = await VoiceUsageContext.LoadAsync(book, chapterId,
                    new FileSystemProductionScriptStore(), await new FileSystemCastingPlanStore().LoadAsync(book));
                Console.WriteLine(usage is null
                    ? "Voice counts unavailable: attribution history is missing or stale."
                    : "Recording attributed speech counts. Voices remain reserved per character.");
            }
            var result = await workflow.ExecuteAsync(
                book,
                libraryPath,
                voiceUsage: usage,
                requiredSpeakers: requiredSpeakers);

            Console.WriteLine();
            Console.WriteLine("Automatic casting complete.");
            Console.WriteLine(
                $"Eligible voices: {result.EligibleVoiceCount}");
            Console.WriteLine(
                $"Assignments:     {result.AssignmentCount}");
            Console.WriteLine(
                $"Existing plan:   " +
                $"{(result.ReusedExistingPlan ? "reused" : "created")}");
            Console.WriteLine(
                $"Casting plan:    {Path.Combine(
                    book.RootPath,
                    "production",
                    "casting.json")}");

            return 0;
        }
        catch (Exception exception) when (
            exception is InvalidDataException or
            IOException or
            HttpRequestException or
            UnauthorizedAccessException or
            UriFormatException or
            System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine(
                $"Automatic casting failed: {exception.Message}");

            return 1;
        }
    }

    internal sealed record PresentationReview(string SourceSha256, string[] Characters, Dictionary<string, string>? Inferences);

    private static async Task<ChapterProductionArtifact> ReviewSpeakingCharactersAsync(BookProject book,
        ChapterProductionArtifact artifact, IStructuredTextGenerator generator)
    {
        var registryStore = new FileSystemCharacterRegistryStore();
        var registry = await registryStore.LoadAsync(book) ?? throw new InvalidDataException("Discover characters before reviewing voices.");
        var production = Path.Combine(book.RootPath, "production");
        var redirectsPath = Path.Combine(production, "character-redirects.json");
        if (File.Exists(redirectsPath))
        {
            var redirects = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(redirectsPath))
                ?? throw new InvalidDataException("Missing character redirects.");
            var known = registry.Characters.Select(character => character.Id).ToHashSet(StringComparer.Ordinal);
            if (redirects.Values.Any(target => !known.Contains(target) || redirects.ContainsKey(target)))
                throw new InvalidDataException("Character redirects must point directly to a canonical, registered character.");
            var original = artifact.Script;
            if (original.Segments.Any(segment => segment.Kind == SegmentKind.Dialogue && redirects.ContainsKey(segment.SpeakerId)))
            {
                artifact = new ChapterProductionArtifact
                {
                    SchemaVersion = artifact.SchemaVersion, BookId = artifact.BookId,
                    SourceSha256 = artifact.SourceSha256, PreparationVersion = artifact.PreparationVersion,
                    Script = new ChapterProductionScript
                    {
                        ChapterId = original.ChapterId, SourceText = original.SourceText,
                        Segments = original.Segments.Select(segment =>
                            segment.Kind == SegmentKind.Dialogue && redirects.TryGetValue(segment.SpeakerId, out var canonical)
                                ? new ProductionSegment
                                {
                                    Index = segment.Index, SourceStart = segment.SourceStart, SourceLength = segment.SourceLength,
                                    SourceText = segment.SourceText, SpeakerId = canonical, Kind = segment.Kind,
                                    Delivery = segment.Delivery, AttributionConfidence = segment.AttributionConfidence,
                                    AttributionRationale = segment.AttributionRationale
                                } : segment).ToArray()
                    }
                };
                await new FileSystemProductionScriptStore().SaveAsync(book, artifact);
            }
        }

        var speakers = artifact.Script.Segments.Where(segment => segment.Kind == SegmentKind.Dialogue)
            .Select(segment => segment.SpeakerId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reviewPath = Path.Combine(production, "presentation-review", artifact.Script.ChapterId + ".json");
        var cached = File.Exists(reviewPath)
            ? JsonSerializer.Deserialize<PresentationReview>(await File.ReadAllTextAsync(reviewPath))
            : null;
        var checkedIds = cached?.SourceSha256 == artifact.SourceSha256
            ? cached.Characters.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unresolved = registry.Characters.Where(character => character.VoicePresentation == "unspecified" &&
            speakers.Contains(character.Id) && !checkedIds.Contains(character.Id)).ToArray();
        if (unresolved.Length == 0) return artifact;

        var results = await new CharacterPresentationVerifier(generator).VerifyWithEvidenceAsync(artifact.Script.SourceText, unresolved);
        var confirmed = unresolved.Where(character => results[character.Id].Presentation != "unspecified")
            .Select(character => new CharacterProfile
            {
                Id = character.Id, DisplayName = character.DisplayName, Aliases = character.Aliases,
                Description = character.Description, VoiceTraits = character.VoiceTraits,
                VoicePresentation = results[character.Id].Presentation, VoicePresentationEvidence = results[character.Id].Evidence,
                IsNamed = character.IsNamed, IsNarrator = character.IsNarrator, Importance = character.Importance
            }).ToArray();
        if (confirmed.Length > 0)
            await registryStore.SaveAsync(book, new CharacterRegistryMerger().Merge(registry, book.Id,
                artifact.Script.ChapterId, artifact.SourceSha256, confirmed));
        checkedIds.UnionWith(unresolved.Select(character => character.Id));
        Directory.CreateDirectory(Path.GetDirectoryName(reviewPath)!);
        var temporary = reviewPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var inferences = cached?.SourceSha256 == artifact.SourceSha256 && cached.Inferences is not null
            ? cached.Inferences : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var character in unresolved)
        {
            var inference = results[character.Id].InferredPresentation;
            if (inference == "unspecified") inferences.Remove(character.Id);
            else inferences[character.Id] = inference;
        }
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new PresentationReview(artifact.SourceSha256, checkedIds.ToArray(), inferences)));
        File.Move(temporary, reviewPath, overwrite: true);
        return artifact;
    }

    private static string? GetOptionValue(
        IReadOnlyList<string> args,
        string option)
    {
        for (var index = 0; index < args.Count; index++)
        {
            if (!string.Equals(
                    args[index],
                    option,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (index + 1 >= args.Count ||
                args[index + 1].StartsWith(
                    "--",
                    StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Option {option} requires a value.");
            }

            return args[index + 1];
        }

        return null;
    }
}
