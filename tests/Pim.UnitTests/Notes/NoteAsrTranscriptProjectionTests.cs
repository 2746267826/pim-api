using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Notes;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteAsrTranscriptProjectionTests
{
    [Fact]
    public void AdaptiveSentenceProjectionRetainsTheRequestForEachChildRange()
    {
        var firstRequest = Guid.NewGuid();
        var secondRequest = Guid.NewGuid();
        const string transcript = "0-0.5 | A: first half\n0.5-1 | A: second half";
        var coverage = "{\"recordFormat\":\"adaptive-transcription-v1\",\"children\":[" +
            $"{{\"requestId\":\"{firstRequest:D}\",\"offsetSamples\":0,\"samples\":8000}}," +
            $"{{\"requestId\":\"{secondRequest:D}\",\"offsetSamples\":8000,\"samples\":8000}}]}}";

        var sentences = NoteAsrTranscriptProjection.Build(CreateStep(16_000), transcript, coverage,
            Guid.NewGuid(), null, out var issue, out _, out _, requireAdaptiveCoverage: true);

        Assert.Null(issue);
        Assert.Equal(new Guid?[] { firstRequest, secondRequest },
            sentences.Select(sentence => sentence.SourceRequestId));
    }

    [Fact]
    public void SentenceCrossingAdaptiveChildBoundaryFallsBackAsAWhole()
    {
        var coverage = "{\"recordFormat\":\"adaptive-transcription-v1\",\"children\":[" +
            $"{{\"requestId\":\"{Guid.NewGuid():D}\",\"offsetSamples\":0,\"samples\":8000}}," +
            $"{{\"requestId\":\"{Guid.NewGuid():D}\",\"offsetSamples\":8000,\"samples\":8000}}]}}";

        var sentences = NoteAsrTranscriptProjection.Build(CreateStep(16_000),
            "0-0.75 | A: crosses boundary\n0.75-1 | B: second", coverage, Guid.NewGuid(), null,
            out var issue, out _, out _, requireAdaptiveCoverage: true);

        Assert.Empty(sentences);
        Assert.Contains("范围", issue, StringComparison.Ordinal);
    }

    [Fact]
    public void AdaptiveCoverageWithAnUnmappedChildFallsBackAsAWhole()
    {
        var coverage = "{\"recordFormat\":\"adaptive-transcription-v1\",\"children\":[" +
            $"{{\"requestId\":\"{Guid.NewGuid():D}\",\"offsetSamples\":0,\"samples\":16000}}," +
            "{\"requestId\":\"invalid\",\"offsetSamples\":0,\"samples\":16000}]";

        var sentences = NoteAsrTranscriptProjection.Build(CreateStep(16_000),
            "0-1 | A: complete result", coverage, Guid.NewGuid(), null,
            out var issue, out _, out _, requireAdaptiveCoverage: true);

        Assert.Empty(sentences);
        Assert.Contains("覆盖缺失或无效", issue, StringComparison.Ordinal);
    }

    [Fact]
    public void ReturningToMachineSentenceProjectionPreservesSpeakerCorrections()
    {
        var speakerId = Guid.NewGuid();
        var step = CreateStep(16_000);
        var machineSentence = new NoteAsrTranscriptSentence
        {
            Id = "result:0", Ordinal = 0, StartSeconds = 0, EndSeconds = 1,
            Text = "machine text", ModelSpeaker = "A"
        };
        step.MachineTranscript = "0-1 | A: machine text";
        step.DisplayedTranscript = "edited text";
        step.MachineTranscriptSentences = [machineSentence];
        step.TranscriptSentences = [new NoteAsrTranscriptSentence
        {
            Id = machineSentence.Id, Ordinal = 0, StartSeconds = 0, EndSeconds = 1,
            Text = "edited text", ModelSpeaker = "A", SpeakerId = speakerId,
            HasSpeakerOverride = true
        }];
        step.TranscriptManuallyModified = true;

        var retained = NoteAsrTranscriptProjection.TrySetWholeText(step, "machine text");

        Assert.True(retained);
        Assert.False(step.TranscriptManuallyModified);
        Assert.Equal(speakerId, Assert.Single(step.TranscriptSentences).SpeakerId);
        Assert.True(step.TranscriptSentences[0].HasSpeakerOverride);
    }

    [Fact]
    public void EffectiveTranscriptIsEmptyWhenEverySentenceHasBeenCleared()
    {
        var step = CreateStep(16_000);
        step.DisplayedTranscript = "";
        step.TranscriptSentences = [
            new NoteAsrTranscriptSentence { Id = "current:0", Text = " " },
            new NoteAsrTranscriptSentence { Id = "current:1", Text = "" }
        ];
        step.PendingTranscript = "";
        step.PendingTranscriptSentences = [
            new NoteAsrTranscriptSentence { Id = "pending:0", Text = "" },
            new NoteAsrTranscriptSentence { Id = "pending:1", Text = "\t" }
        ];

        Assert.Equal("", NoteAsrTranscriptProjection.EffectiveText(step));
        Assert.Equal("", NoteAsrTranscriptProjection.EffectivePendingText(step));
    }

    [Fact]
    public void SentenceDtosUseRecordingLocalTimeAndResultIdentityChangesWithMachineResult()
    {
        var evidenceId = Guid.NewGuid();
        var step = CreateStep(16_000);
        step.RecordingOffset = 60 * NoteAsrPlan.SampleRate;
        step.DisplayedTranscript = step.MachineTranscript = "0.25-0.75 | first sentence";
        step.DisplayedEvidenceId = evidenceId;
        NoteAsrTranscriptProjection.EnsureCurrent(step);

        var sentence = Assert.Single(NoteAsrTranscriptProjection.ToDto(step, []));

        Assert.Equal(60.25, sentence.StartSeconds);
        Assert.Equal(60.75, sentence.EndSeconds);
        var originalIdentity = NoteAsrTranscriptProjection.ResultIdentity(step);
        step.MachineTranscript = "different result";
        Assert.NotEqual(originalIdentity, NoteAsrTranscriptProjection.ResultIdentity(step));
    }

    [Fact]
    public void AcceptedHistoricalResultBuildsSentenceProjectionWithItsSourceRequestIdentity()
    {
        var evidenceId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var step = CreateStep(16_000);
        step.Current.RequestId = requestId;
        const string transcript = "0-0.5 | A: first\n0.5-1 | B: second";

        NoteAsrTranscriptProjection.EnsureCurrentFromAcceptedResult(step, transcript,
            MimoTranscriptParser.CreateCoverageJson(transcript, 1), evidenceId, requestId, evidenceId,
            receiptKind: "local");

        var sentences = NoteAsrTranscriptProjection.ToDto(step, []);
        Assert.Equal(new[] { "first", "second" }, sentences.Select(sentence => sentence.Text));
        Assert.All(sentences, sentence => Assert.Contains(requestId.ToString("N"), sentence.Id,
            StringComparison.Ordinal));
        Assert.All(sentences, sentence => Assert.Equal(requestId, sentence.SourceRequestId));
    }

    [Fact]
    public void AcceptedHistoricalResultDoesNotReplaceAManuallyClearedTranscript()
    {
        var step = CreateStep(16_000);
        step.DisplayedTranscript = "";
        step.TranscriptManuallyCleared = true;

        NoteAsrTranscriptProjection.EnsureCurrentFromAcceptedResult(step,
            "0-1 | A: accepted machine text", null, Guid.NewGuid(), Guid.NewGuid());

        Assert.Equal("", step.DisplayedTranscript);
        Assert.True(step.TranscriptManuallyCleared);
        Assert.Empty(step.TranscriptSentences);
    }

    private static NoteAsrStep CreateStep(long samples) => new()
    {
        Index = 0, RecordingId = Guid.NewGuid(), Path = "recording.wav",
        Sha256 = new string('a', 64), Samples = samples, Attempts = [new NoteAsrAttempt()]
    };
}
