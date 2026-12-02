using System.Text.Json;
using StoryCast.Application.Attribution;
using StoryCast.Application.TextGeneration;
using StoryCast.Domain.Characters;

namespace StoryCast.Application.Tests.Attribution;

public sealed class CharacterPresentationVerifierTests
{
    [Theory]
    [InlineData("Davis watched James. He smiled.")]
    [InlineData("Davis watched James, his smile widening.")]
    public async Task RejectsPronounsBelongingToAnotherNamedCharacter(string prose)
    {
        var generator = new Generator(JsonSerializer.Serialize(new { characters = new[] {
            new { id = "davis", presentation = "male", evidence = new[] { prose } },
            new { id = "james", presentation = "unspecified", evidence = Array.Empty<string>() } } }));
        var result = await new CharacterPresentationVerifier(generator).VerifyAsync(prose,
            [new() { Id = "davis", DisplayName = "Davis" }, new() { Id = "james", DisplayName = "James" }]);
        Assert.Equal("unspecified", result["davis"]);
    }

    [Fact]
    public async Task RejectsFemaleObjectPronounForThePersonApproaching()
    {
        const string text = "Neolu approached her.";
        var generator = new Generator(JsonSerializer.Serialize(new { characters = new[] {
            new { id = "student", presentation = "female", evidence = new[] { text } } } }));
        var result = await new CharacterPresentationVerifier(generator).VerifyAsync(text,
            [new() { Id = "student", DisplayName = "Neolu" }]);
        Assert.Equal("unspecified", result["student"]);
    }

    [Theory]
    [InlineData("Neolu approached him one day and gave him a list of books he might find useful.")]
    [InlineData("Zorian was annoyed. His displeasure evaporated when Neolu approached him.")]
    [InlineData("He laughed. Neolu recommended books about making sure your letters could not be traced.")]
    public async Task RejectsPronounsBelongingToThePersonApproached(string text)
    {
        var generator = new Generator(JsonSerializer.Serialize(new { characters = new[] {
            new { id = "student", presentation = "male", evidence = new[] { text } } } }));
        var result = await new CharacterPresentationVerifier(generator).VerifyAsync(text,
            [new() { Id = "student", DisplayName = "Neolu" }]);
        Assert.Equal("unspecified", result["student"]);
    }

    [Fact]
    public async Task IndependentlyChecksEveryIdentityWithoutSeeingProposedPresentations()
    {
        var generator = new Generator("""
            {"characters":[{"id":"maren","presentation":"female","evidence":["Maren lifted her hammer."]},
            {"id":"torin","presentation":"male","evidence":["Torin drew his sword."]}]}
            """);
        var result = await new CharacterPresentationVerifier(generator).VerifyAsync(
            "Maren lifted her hammer. Torin drew his sword.",
            [new() { Id = "maren", DisplayName = "Maren", VoicePresentation = "male" },
             new() { Id = "torin", DisplayName = "Torin", VoicePresentation = "unspecified" }]);
        Assert.Equal("female", result["maren"]);
        Assert.Equal("male", result["torin"]);
        Assert.DoesNotContain("VoicePresentation", generator.Prompt);
    }

    [Theory]
    [InlineData("Maren lowered her hammer.")]
    [InlineData("Torin drew his sword.")]
    [InlineData("Maren lifted her hammer.")]
    [InlineData("Maren followed Torin, his sword drawn and her hammer raised.")]
    public async Task RejectsInventedWrongIdentityOrWrongPresentationEvidence(string evidence)
    {
        var generator = new Generator(JsonSerializer.Serialize(new { characters = new[] {
            new { id = "maren", presentation = "male", evidence = new[] { evidence } } } }));
        var result = await new CharacterPresentationVerifier(generator).VerifyAsync(
            "Maren lifted her hammer. Torin drew his sword. Maren followed Torin, his sword drawn and her hammer raised.",
            [new() { Id = "maren", DisplayName = "Maren" }]);
        Assert.Equal("unspecified", result["maren"]);
        Assert.Equal(3, generator.Calls);
    }

    [Fact]
    public async Task MissingEvidenceCanBeCorrectedAutomatically()
    {
        var generator = new Generator(
            """{"characters":[{"id":"maren","presentation":"female","evidence":[]}]}""",
            """{"characters":[{"id":"maren","presentation":"female","evidence":["Maren lifted her hammer."]}]}""");
        var result = await new CharacterPresentationVerifier(generator).VerifyAsync(
            "Maren lifted her hammer.", [new() { Id = "maren", DisplayName = "Maren" }]);
        Assert.Equal("female", result["maren"]);
        Assert.Equal(2, generator.Calls);
        Assert.Contains("Rejected evidence", generator.Prompt);
    }

    [Theory]
    [InlineData("Aerin", "Raven moved forward as for Aerin, she was left coughing.", "The clause after as for names Aerin as the referent of she.")]
    [InlineData("Aphrodite", "Raven stood before the goddess of bounty.", "The title goddess of bounty identifies Aphrodite in this scene.")]
    [InlineData("Girl-01", "The injured girl expressed her gratitude.", "The injured girl is the speaker described in the character profile.")]
    [InlineData("Elf Woman", "Her party member, another elven woman dressed in a sundress, giggled.", "The appositive identifies the party member as an elven woman.")]
    public async Task AcceptsContextualEvidenceWithAnExactSourceQuote(string name, string text, string explanation)
    {
        var generator = new Generator(JsonSerializer.Serialize(new { characters = new[] {
            new { id = "role", presentation = "female", evidence = new[] { text }, referenceExplanation = explanation } } }));
        var result = await new CharacterPresentationVerifier(generator).VerifyWithEvidenceAsync(text,
            [new() { Id = "role", DisplayName = name }]);
        Assert.Equal("female", result["role"].Presentation);
        Assert.Equal(text, Assert.Single(result["role"].Evidence));
    }

    [Fact]
    public async Task RejectsFabricatedQuoteEvenWithAContextualExplanation()
    {
        var generator = new Generator("""
            {"characters":[{"id":"maren","presentation":"female","evidence":["Maren lifted her hammer."],
            "referenceExplanation":"The possessive her refers to Maren."}]}
            """);
        var result = await new CharacterPresentationVerifier(generator).VerifyWithEvidenceAsync(
            "Maren lifted the hammer.", [new() { Id = "maren", DisplayName = "Maren" }]);
        Assert.Equal("unspecified", result["maren"].Presentation);
        Assert.Empty(result["maren"].Evidence);
    }

    [Fact]
    public async Task KeepsIncidentalPresentationSeparateFromConfirmedEvidence()
    {
        var generator = new Generator("""
            {"characters":[{"id":"maid","presentation":"unspecified","inferredPresentation":"female",
            "referenceExplanation":"","evidence":[]}]}
            """);
        var result = await new CharacterPresentationVerifier(generator).VerifyWithEvidenceAsync(
            "The maid knocked.", [new() { Id = "maid", DisplayName = "Maid" }]);
        Assert.Equal("unspecified", result["maid"].Presentation);
        Assert.Equal("female", result["maid"].InferredPresentation);
        Assert.Empty(result["maid"].Evidence);
    }

    private sealed class Generator(params string[] responses) : IStructuredTextGenerator
    {
        public int Calls { get; private set; }
        public string Prompt { get; private set; } = "";
        public Task<string> GenerateAsync(string systemPrompt, string userPrompt, JsonElement jsonSchema,
            CancellationToken cancellationToken = default)
        {
            Prompt = userPrompt;
            return Task.FromResult(responses[Math.Min(Calls++, responses.Length - 1)]);
        }
    }
}
