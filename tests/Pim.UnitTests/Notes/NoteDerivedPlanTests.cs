using System.Text;
using Pim.Core.Ai;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Notes;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteDerivedPlanTests
{
    [Theory]
    [InlineData("mimo-v2.6-flash")]
    [InlineData("mimo-v2.6-pro")]
    [InlineData("mimo-v2.6-pro-ultraspeed")]
    public void MimoCatalogDocumentsContextAndImageEstimatorWithoutClaimingHostedTextTokenizer(
        string model)
    {
        var capabilities = AiModelInputCapabilityCatalog.Describe(
            AiModelInputCapabilityCatalog.MimoEndpoint, model);

        Assert.Equal("documented", capabilities.Status);
        Assert.Equal<long?>(1_000_000L, capabilities.ContextWindowTokens);
        Assert.Equal<long?>(131_072L, capabilities.ProviderMaxOutputTokens);
        Assert.Null(capabilities.ProviderRequestBodyMaxBytes);
        Assert.Null(capabilities.TextTokenEstimatorId);
        Assert.Equal("remote-url-only", capabilities.AudioInputTransport);
        Assert.Null(capabilities.MaxBase64AudioPayloadBytes);
        Assert.Empty(capabilities.AudioMediaTypes);
        Assert.Equal<long?>(50_000_000L, capabilities.MaxBase64ImagePayloadBytes);
        Assert.False(string.IsNullOrWhiteSpace(capabilities.AudioTokenEstimatorId));
        Assert.Equal(AiModelInputCapabilityCatalog.MimoImageTokenEstimatorId,
            capabilities.ImageTokenEstimatorId);
        Assert.Contains(capabilities.Evidence,
            evidence => evidence.Uri.Contains("summary/model", StringComparison.Ordinal));
        Assert.Contains(capabilities.Evidence,
            evidence => evidence.Uri.Contains("api/chat/openai-api-post",
                StringComparison.Ordinal));
        Assert.Contains(capabilities.Evidence,
            evidence => evidence.Uri.Contains("multimodal-understanding/image-understanding",
                StringComparison.Ordinal));
        Assert.Contains(capabilities.Evidence,
            evidence => evidence.Uri.Contains("multimodal-understanding/audio-understanding",
                StringComparison.Ordinal));
        Assert.Contains(capabilities.Evidence,
            evidence => evidence.Uri.Contains("text-generation/deep-thinking",
                StringComparison.Ordinal));

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(
            NoteDerivedFixture.CreateMaterial(withAudio: false)) with { InputCapabilities = capabilities });

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "model_text_token_estimator_unknown");
        Assert.DoesNotContain(plan.InitialCoverage.Issues,
            issue => issue.Code == "model_request_body_budget_unknown");
        Assert.DoesNotContain(plan.InitialCoverage.Issues,
            issue => issue.Code == "application_request_body_budget_unknown");
        Assert.DoesNotContain(plan.Steps,
            step => step.Kind is NoteDerivedStepKind.ImageEvidence or
                NoteDerivedStepKind.RecordSynthesis or NoteDerivedStepKind.AnalysisSynthesis);
    }

    [Theory]
    [InlineData(2048, 4096, 8192)]
    [InlineData(4096, 4096, 8100)]
    [InlineData(32, 256, 8)]
    [InlineData(31, 264, 8)]
    [InlineData(1, 1, 9)]
    public void MimoImageTokenEstimatorReproducesPublishedAlgorithm(int width, int height,
        long expectedTokens)
    {
        var estimated = AiModelImageTokenEstimator.Estimate(
            AiModelInputCapabilityCatalog.MimoImageTokenEstimatorId, width, height);

        Assert.Equal(expectedTokens, estimated);
    }

    [Fact]
    public void Base64PayloadEstimateIncludesPaddingAndFourToThreeExpansion()
    {
        Assert.Equal(0, AiVisionMaterialService.Base64PayloadByteCount(0));
        Assert.Equal(4, AiVisionMaterialService.Base64PayloadByteCount(1));
        Assert.Equal(4, AiVisionMaterialService.Base64PayloadByteCount(2));
        Assert.Equal(4, AiVisionMaterialService.Base64PayloadByteCount(3));
        Assert.Equal(50_000_000,
            AiVisionMaterialService.Base64PayloadByteCount(37_500_000));
        Assert.Equal(50_000_004,
            AiVisionMaterialService.Base64PayloadByteCount(37_500_001));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void NonPositiveDocumentedContextWindowBlocksBeforePlanning(long contextWindowTokens)
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            ContextWindowTokens = contextWindowTokens
        };

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material,
            [NoteDerivedFixture.Image(0, 2, "Photo", NoteDerivedFixture.Digest([1]), 128)]) with
        {
            InputCapabilities = capabilities
        });

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "model_context_window_unknown");
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public void EffectiveOutputReservationAboveProviderMaximumBlocksBeforePlanning()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            EffectiveOutputTokens = 8_193
        };

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material) with
        {
            InputCapabilities = capabilities
        });

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "model_output_budget_exceeded");
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public void AllImagesAreKeptInStableSdkBatchesAndSynthesisKeysAreExact()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var images = Enumerable.Range(0, 9).Select(index => NoteDerivedFixture.Image(
            index, index + 2, index % 2 == 0 ? "Photo" : "InkPreview",
            NoteDerivedFixture.Digest([(byte)index]), 3 * 1024 * 1024)).ToArray();
        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material, images) with
        {
            InputCapabilities = NoteDerivedFixture.SyntheticCapabilities with
            {
                ProviderRequestBodyMaxBytes = 10L * 1024 * 1024
            }
        });

        Assert.Equal(new[]
        {
            "image-batch:0001", "image-batch:0002", "image-batch:0003",
            "image-batch:0004", "image-batch:0005",
            "record-synthesis", "analysis-synthesis"
        }, plan.Steps.Select(x => x.Key));
        Assert.Equal(new[] { 2, 2, 2, 2, 1 },
            plan.Steps.Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence)
                .Select(x => x.Images.Count));
        Assert.Equal(9, plan.Steps.Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence)
            .SelectMany(x => x.Images).Select(x => x.Ordinal)
            .Distinct().Count());
        Assert.Equal(["image-batch:0001", "image-batch:0002", "image-batch:0003",
                "image-batch:0004", "image-batch:0005"],
            plan.Steps.Single(x => x.Key == "record-synthesis").DependsOn);
        Assert.Equal(["record-synthesis"],
            plan.Steps.Single(x => x.Key == "analysis-synthesis").DependsOn);
        Assert.Equal(9, plan.InitialCoverage.Photos + plan.InitialCoverage.InkPreviews);
        Assert.Equal(5, plan.InitialCoverage.VisionBatches);
        Assert.Empty(plan.InitialCoverage.Issues);
    }

    [Fact]
    public void UnknownProviderBodyCapKeepsTheCompleteEvidenceAndSynthesisPlan()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var image = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1, 2, 3]), 128);
        var audioBytes = material.Content[^1];
        var audio = new NoteDerivedAudioInput(0, material.RecordingId, 1, 1,
            material.Content.Count - 1, $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
            NoteDerivedFixture.Digest(audioBytes), 0, 160, audioBytes.LongLength,
            "recording-audio.wav");
        var input = NoteDerivedFixture.Snapshot(material, [image]) with
        {
            Audio = [audio],
            InputCapabilities = NoteDerivedFixture.SyntheticCapabilities with
            {
                ProviderRequestBodyMaxBytes = null
            }
        };
        var plan = new NoteDerivedPlanner().Build(input);

        var record = Assert.Single(plan.Steps);
        Assert.Equal(NoteDerivedStepKind.RecordSynthesis, record.Kind);
        Assert.True(record.SingleCall);
        Assert.Single(record.Images);
        Assert.Single(record.Audio!);
        Assert.Empty(record.DependsOn);
        Assert.Equal(1, plan.InitialCoverage.VisionBatches);
        Assert.Empty(plan.InitialCoverage.Issues);
    }

    [Fact]
    public void ImageBatchCountFollowsProfileBudgetsInsteadOfLegacyFourImageLimit()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var images = Enumerable.Range(0, 5).Select(index => NoteDerivedFixture.Image(
            index, index + 2, "Photo", NoteDerivedFixture.Digest([(byte)index]), 128)).ToArray();

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material, images));

        var record = Assert.Single(plan.Steps);
        Assert.Equal(NoteDerivedStepKind.RecordSynthesis, record.Kind);
        Assert.Equal(5, record.Images.Count);
        Assert.True(record.SingleCall);
        Assert.Empty(plan.InitialCoverage.Issues);
    }

    [Fact]
    public void ImageEvidenceBatchesReserveTheFinalRecordAndAnalysisBudgetsBeforeDispatch()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var images = Enumerable.Range(0, 9).Select(index => NoteDerivedFixture.Image(
            index, index + 2, "Photo", NoteDerivedFixture.Digest([(byte)index]),
            3 * 1024 * 1024)).ToArray();
        var input = NoteDerivedFixture.Snapshot(material, images) with
        {
            InputCapabilities = NoteDerivedFixture.SyntheticCapabilities with
            {
                ProviderRequestBodyMaxBytes = 10L * 1024 * 1024
            }
        };

        var plan = new NoteDerivedPlanner().Build(input);

        Assert.Empty(plan.InitialCoverage.Issues);
        var imageSteps = plan.Steps.Where(step =>
            step.Kind == NoteDerivedStepKind.ImageEvidence).ToArray();
        Assert.Equal(5, imageSteps.Length);
        var recordStep = plan.Steps.Single(step =>
            step.Kind == NoteDerivedStepKind.RecordSynthesis);
        var analysisStep = plan.Steps.Single(step =>
            step.Kind == NoteDerivedStepKind.AnalysisSynthesis);
        Assert.InRange(recordStep.MaxOutputCharacters, 1_000,
            NoteDerivedLimits.MaxDerivedContentCharacters);
        Assert.Equal(recordStep.MaxOutputCharacters, analysisStep.MaxOutputCharacters);
        Assert.All(imageSteps, step =>
            Assert.InRange(step.MaxOutputCharacters, 1_000, NoteDerivedLimits.MaxEvidenceCharsPerStep));

        var evidence = imageSteps.Select(step => new NoteDerivedEvidence(step.Key, Guid.Empty,
            new string('\uFFFF', step.MaxOutputCharacters), step.Images)).ToArray();
        var recordPrompt = NoteDerivedPrompts.Record(input, evidence,
            compactImageInventory: true);
        var analysisPrompt = NoteDerivedPrompts.Analysis(input, Guid.Empty,
            new string('\uFFFF', recordStep.MaxOutputCharacters), evidence,
            compactImageInventory: true);

        Assert.True(NoteDerivedPlanner.FitsSynthesisRequest(input, recordPrompt, []));
        Assert.True(NoteDerivedPlanner.FitsSynthesisRequest(input, analysisPrompt, []));
    }

    [Fact]
    public void FinalSynthesisPromptChecksProfileAndApplicationWireBudgetsBeforeDispatch()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var input = NoteDerivedFixture.Snapshot(material);
        var prompt = new string('x', 16_384);
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            ContextWindowTokens = 1_000_000,
            ProviderRequestBodyMaxBytes = 8_192
        };

        Assert.False(NoteDerivedPlanner.FitsSynthesisRequest(
            input with { InputCapabilities = capabilities }, prompt, []));

        capabilities = capabilities with
        {
            ProviderRequestBodyMaxBytes = null,
            ApplicationRequestBodyCeilingBytes = 8_192
        };
        Assert.False(NoteDerivedPlanner.FitsSynthesisRequest(
            input with { InputCapabilities = capabilities }, prompt, []));
    }

    [Fact]
    public void PersistedV9MultimodalRecordRetainsItsSingleCallOutputShape()
    {
        var image = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1, 2, 3]), 128);
        var legacyStep = new NoteDerivedStepState
        {
            Key = NoteDerivedPrompts.RecordKey,
            Kind = NoteDerivedStepKind.RecordSynthesis,
            Images = [image]
        };

        Assert.True(NoteDerivedReceipts.IsSingleCall("note-derived-v9", legacyStep));
        Assert.False(NoteDerivedReceipts.IsSingleCall(NoteDerivedLimits.PlanVersion, legacyStep));
    }

    [Fact]
    public void ImageBatchAboveTwelveMiBRemainsPlannableWithinDeclaredProfileAndPimBudgets()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var image = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1]), 9 * 1024 * 1024 + 1);
        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material, [image]));

        Assert.True(AiVisionMaterialService.Base64PayloadByteCount(image.SizeBytes) >
            AiTextResponseLimitHandler.MaxRequestBodyBytes);
        var record = Assert.Single(plan.Steps);
        Assert.Equal(NoteDerivedStepKind.RecordSynthesis, record.Kind);
        Assert.True(record.SingleCall);
        Assert.Single(record.Images);
        Assert.DoesNotContain(plan.InitialCoverage.Issues,
            issue => issue.Code == "vision_request_body_budget");
    }

    [Fact]
    public void RejectedUnsentCompleteCallLargerThanEstimateReplansIntoBudgetedSteps()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            MaxImagePixels = 4_000
        };
        var sourceBytes = NoteDerivedFixture.CreateRgbaPng(120, 80, 90, 120, 150, 255);
        var sourceSha256 = NoteDerivedFixture.Digest(sourceBytes);
        var adaptation = NoteDerivedImageAdapter.Build("Photo", "image/png",
            sourceBytes, null, capabilities);
        var adaptedViews = adaptation.Views.Select(item => item.View).ToArray();
        Assert.Contains(adaptedViews, view => view.Kind == "overview");
        Assert.Contains(adaptedViews, view => view.Kind == "tile");
        var firstOccurrence = NoteDerivedFixture.Image(0, 2, "Photo", sourceSha256,
            sourceBytes.LongLength) with
        {
            WidthPixels = adaptation.WidthPixels,
            HeightPixels = adaptation.HeightPixels,
            Views = adaptedViews,
            View = adaptedViews[0]
        };
        var copiedOccurrence = firstOccurrence with
        {
            Ordinal = 1,
            BlockId = Guid.NewGuid().ToString("D")
        };
        var input = NoteDerivedFixture.Snapshot(material,
            [firstOccurrence, copiedOccurrence]) with
        {
            InputCapabilities = capabilities
        };
        var planner = new NoteDerivedPlanner();
        var original = planner.Build(input);

        var direct = Assert.Single(original.Steps);
        Assert.Equal(NoteDerivedStepKind.RecordSynthesis, direct.Kind);
        Assert.True(direct.SingleCall);
        var prompt = NoteDerivedPrompts.Record(original.Input, [], directMultimodal: true);
        var estimatedBodyBytes = NoteDerivedPlanner.EstimateSdkBodyBytesWithEnvelopeReserve(
            prompt, direct.Images.Select(image =>
                (image.View!.SizeBytes, image.View.ContentType)).ToArray(),
            (direct.Audio ?? []).Select(audio => audio.SizeBytes).ToArray());
        var measuredRejectedBodyBytes = estimatedBodyBytes + 128;

        var replanned = planner.ReplanAfterUnsentSingleCallBodyRejection(original,
            measuredRejectedBodyBytes);

        Assert.True(measuredRejectedBodyBytes > estimatedBodyBytes);
        Assert.Equal(estimatedBodyBytes - 1,
            replanned.Input.InputCapabilities!.ApplicationRequestBodyCeilingBytes);
        Assert.True(replanned.Input.InputCapabilities!.ApplicationRequestBodyCeilingBytes <
            input.InputCapabilities!.ApplicationRequestBodyCeilingBytes);
        Assert.Contains(replanned.Steps, step =>
            step.Kind == NoteDerivedStepKind.ImageEvidence);
        Assert.Contains(replanned.Steps, step =>
            step.Kind == NoteDerivedStepKind.RecordSynthesis && !step.SingleCall);
        Assert.DoesNotContain(replanned.Steps, step => step.SingleCall);
        var expectedViews = direct.Images.Select(image =>
        {
            var view = image.View!;
            return (image.Ordinal, image.BlockId, image.Path, image.Sha256,
                image.InkRevisionSha256, view.ViewId, view.Kind, view.RegionX, view.RegionY,
                view.RegionWidth, view.RegionHeight, view.Sha256, view.SourceSha256,
                view.InkRevisionSha256, view.AdapterPolicyRevision);
        }).ToArray();
        var replannedImages = replanned.Steps
            .Where(step => step.Kind == NoteDerivedStepKind.ImageEvidence)
            .SelectMany(step => step.Images).ToArray();
        var actualViews = replannedImages.Select(image =>
        {
            var view = image.View!;
            return (image.Ordinal, image.BlockId, image.Path, image.Sha256,
                image.InkRevisionSha256, view.ViewId, view.Kind, view.RegionX, view.RegionY,
                view.RegionWidth, view.RegionHeight, view.Sha256, view.SourceSha256,
                view.InkRevisionSha256, view.AdapterPolicyRevision);
        }).ToArray();
        Assert.Equal(expectedViews, actualViews);
        Assert.Equal(2, replannedImages.Select(image => image.BlockId).Distinct().Count());
        Assert.Equal(adaptedViews.Length * 2, replannedImages.Length);
        Assert.Empty(replanned.InitialCoverage.Issues);
    }

    [Fact]
    public void WebpAndSourcesAboveLegacyImageLimitRemainPlannableWhenDerivedViewsFit()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var photo = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1]), 12 * 1024 * 1024, "assets/photo.webp") with
        {
            ContentType = "image/webp"
        };
        var photoView = photo.Views.Single() with { SizeBytes = 2 * 1024 * 1024 };
        var ink = NoteDerivedFixture.Image(1, 3, "InkPreview",
            NoteDerivedFixture.Digest([2]), 12 * 1024 * 1024);
        var inkView = ink.Views.Single() with { SizeBytes = 2 * 1024 * 1024 };
        var images = new[]
        {
            photo with { Views = [photoView] },
            ink with { Views = [inkView] }
        };
        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material, images));

        Assert.DoesNotContain(plan.InitialCoverage.Issues, x =>
            x.Code is "image_webp_unsupported" or "image_size_limit");
        var record = Assert.Single(plan.Steps);
        Assert.True(record.SingleCall);
        Assert.Equal(2, record.Images.Count);
        Assert.Equal(2, plan.InitialCoverage.Photos + plan.InitialCoverage.InkPreviews);
        Assert.Empty(plan.InitialCoverage.Issues);
    }

    [Fact]
    public void RepeatedAssetOccurrencesKeepTheirOwnOrderAndBlockIdentity()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var first = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1]), 128, "assets/shared.png");
        var second = first with
        {
            Ordinal = 2,
            BlockId = Guid.NewGuid().ToString("D"),
            BeforeText = "Between image blocks",
            AfterText = "Text after the repeated occurrence"
        };
        first = first with
        {
            BeforeText = "Text before the first occurrence",
            AfterText = "Between image blocks"
        };

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material,
            [second, first]));

        var images = plan.Steps.Where(step => step.Kind == NoteDerivedStepKind.ImageEvidence ||
                step.Kind == NoteDerivedStepKind.RecordSynthesis && step.SingleCall)
            .SelectMany(step => step.Images).ToArray();
        Assert.Equal(new[] { 0, 2 }, images.Select(image => image.Ordinal));
        Assert.Equal(new[] { first.BlockId, second.BlockId }, images.Select(image => image.BlockId));
        Assert.All(images, image => Assert.Equal("assets/shared.png", image.Path));
        var prompt = NoteDerivedPrompts.Record(plan.Input, [], directMultimodal: true);
        Assert.Contains("Text before the first occurrence", prompt, StringComparison.Ordinal);
        Assert.Contains("Between image blocks", prompt, StringComparison.Ordinal);
        Assert.Contains("Text after the repeated occurrence", prompt, StringComparison.Ordinal);
        Assert.True(prompt.IndexOf("Text before the first occurrence", StringComparison.Ordinal) <
            prompt.IndexOf("Text after the repeated occurrence", StringComparison.Ordinal));
        Assert.Empty(plan.InitialCoverage.Issues);
    }

    [Fact]
    public void ImageViewOutsideOrientedSourceBoundsIsRejectedBeforeBatching()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var image = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1]), 128);
        var invalidView = image.Views.Single() with { RegionX = 63, RegionWidth = 2 };

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material,
            [image with { Views = [invalidView] }]));

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "image_view_manifest_invalid");
        Assert.DoesNotContain(plan.Steps,
            step => step.Kind == NoteDerivedStepKind.ImageEvidence);
    }

    [Fact]
    public void ImageTileUnionWithAHoleIsRejectedBeforeBatching()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var image = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1]), 128);
        var overview = View(image, "overview", "overview", 0, 0, 64, 64, 64, 64);
        var left = View(image, "tile-0001", "tile", 0, 0, 32, 64, 32, 64);
        var right = View(image, "tile-0002", "tile", 33, 0, 31, 64, 31, 64);

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material,
            [image with { Views = [overview, left, right] }]));

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "image_view_coverage_invalid");
        Assert.DoesNotContain(plan.Steps,
            step => step.Kind == NoteDerivedStepKind.ImageEvidence);
    }

    [Fact]
    public void ImageTilesMustOverlapEvenWhenTheirUnionCoversTheSource()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var image = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1]), 128);
        var overview = View(image, "overview", "overview", 0, 0, 64, 64, 64, 64);
        var left = View(image, "tile-0001", "tile", 0, 0, 32, 64, 32, 64);
        var right = View(image, "tile-0002", "tile", 32, 0, 32, 64, 32, 64);

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material,
            [image with { Views = [overview, left, right] }]));

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "image_view_coverage_invalid");
    }

    [Fact]
    public void ImageTileCoverageCannotRelyOnlyOnDiagonalOverlap()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var image = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1]), 128);
        var overview = View(image, "overview", "overview", 0, 0, 200, 200, 100, 100);
        var topLeft = View(image, "tile-0001", "tile", 0, 0, 120, 120, 120, 120);
        var topRight = View(image, "tile-0002", "tile", 100, 0, 100, 100, 100, 100);
        var bottomLeft = View(image, "tile-0003", "tile", 0, 100, 100, 100, 100, 100);
        var bottomRight = View(image, "tile-0004", "tile", 100, 100, 100, 100, 100, 100);

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material,
            [image with
            {
                WidthPixels = 200,
                HeightPixels = 200,
                Views = [overview, topLeft, topRight, bottomLeft, bottomRight]
            }]));

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "image_view_coverage_invalid");
        Assert.DoesNotContain(plan.Steps,
            step => step.Kind == NoteDerivedStepKind.ImageEvidence);
    }

    [Fact]
    public void ImageTilesMustPreserveRowMajorManifestOrder()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var image = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1]), 128);
        var overview = View(image, "overview", "overview", 0, 0, 64, 64, 32, 32);
        var left = View(image, "tile-0001", "tile", 0, 0, 40, 64, 40, 64);
        var right = View(image, "tile-0002", "tile", 24, 0, 40, 64, 40, 64);

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material,
            [image with { Views = [overview, right, left] }]));

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "image_view_coverage_invalid");
    }

    [Fact]
    public void DerivedViewReceiptMustBindTheSourceAndAdapterPolicyRevision()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var image = NoteDerivedFixture.Image(0, 2, "Photo",
            NoteDerivedFixture.Digest([1]), 128);
        var changed = image.Views.Single() with
        {
            SourceSha256 = NoteDerivedFixture.Digest([2])
        };

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material,
            [image with { Views = [changed] }]));

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "image_view_manifest_invalid");

        var policyChanged = image.Views.Single() with
        {
            AdapterPolicyRevision = "stale-adapter-policy-v1"
        };
        var policyPlan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material,
            [image with { Views = [policyChanged] }]));
        Assert.Contains(policyPlan.InitialCoverage.Issues,
            issue => issue.Code == "image_view_manifest_invalid");
    }

    [Fact]
    public void InkDerivedViewMustBindTheFrozenInkRevision()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var image = NoteDerivedFixture.Image(0, 2, "InkPreview",
            NoteDerivedFixture.Digest([1]), 128);
        var changedRevision = NoteDerivedFixture.Digest([2]);
        var changedView = image.Views.Single() with
        {
            InkRevisionSha256 = changedRevision
        };

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material,
            [image with { Views = [changedView] }]));

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "image_view_manifest_invalid");
    }

    [Fact]
    public void InkViewsUseFrozenVectorAndBindMatchingPreviewIdentity()
    {
        const string inkJson = "{\"width\":1500,\"height\":1000,\"strokes\":[]}";
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            MaxImagePixels = 1_000_000
        };
        var firstPreview = NoteDerivedFixture.CreateRgbaPng(1500, 1000, 255, 255, 255, 255);
        var secondPreview = NoteDerivedFixture.CreateRgbaPng(1500, 1000, 24, 42, 180, 255);

        var first = NoteDerivedImageAdapter.Build("InkPreview", "image/png",
            firstPreview, inkJson, capabilities);
        var second = NoteDerivedImageAdapter.Build("InkPreview", "image/png",
            secondPreview, inkJson, capabilities);

        Assert.Equal(1500, first.WidthPixels);
        Assert.Equal(1000, first.HeightPixels);
        Assert.Equal(new[] { "overview", "tile", "tile" },
            first.Views.Select(view => view.View.Kind));
        var tiles = first.Views.Where(view => view.View.Kind == "tile").ToArray();
        Assert.Equal(0, tiles[0].View.RegionX);
        Assert.Equal(500, tiles[1].View.RegionX);
        Assert.True(tiles[0].View.RegionX + tiles[0].View.RegionWidth >
            tiles[1].View.RegionX);
        Assert.Equal(NoteDerivedFixture.Digest(firstPreview),
            first.Views[0].View.SourceSha256);
        Assert.Equal(NoteDerivedFixture.Digest(secondPreview),
            second.Views[0].View.SourceSha256);
        var inkRevision = NoteDerivedFixture.Digest(Encoding.UTF8.GetBytes(inkJson));
        Assert.All(first.Views, view => Assert.Equal(inkRevision, view.View.InkRevisionSha256));
        Assert.All(second.Views, view => Assert.Equal(inkRevision, view.View.InkRevisionSha256));
        Assert.Equal(first.Views.Count, second.Views.Count);
        for (var index = 0; index < first.Views.Count; index++)
            Assert.True(first.Views[index].Bytes.SequenceEqual(second.Views[index].Bytes));
    }

    [Fact]
    public void InkPreviewAspectMustMatchTheFrozenVectorCanvas()
    {
        var preview = NoteDerivedFixture.CreateRgbaPng(320, 179, 255, 255, 255, 255);
        var error = Assert.Throws<NoteDerivedImageAdaptationException>(() =>
            NoteDerivedImageAdapter.Build("InkPreview", "image/png", preview,
                "{\"width\":640,\"height\":360,\"strokes\":[]}",
                NoteDerivedFixture.SyntheticCapabilities));

        Assert.Equal("ink_preview_vector_mismatch", error.Code);
    }

    [Fact]
    public void InvalidInkVectorProducesASpecificAdaptationFailure()
    {
        var error = Assert.Throws<NoteDerivedImageAdaptationException>(() =>
            NoteDerivedImageAdapter.Build("InkPreview", "image/png", [1, 2, 3],
                "{\"width\":320,\"height\":180,\"strokes\":null}",
                NoteDerivedFixture.SyntheticCapabilities));

        Assert.Equal("ink_vector_invalid", error.Code);
    }

    [Fact]
    public void AudioCapabilityMustResolveToExecutableEstimator()
    {
        Assert.False(Pim.Infrastructure.Ai.AiModelAudioTokenEstimator.TryEstimate(
            "provider-claims-an-unknown-audio-estimator", [128, 256], out _));
    }

    [Fact]
    public void MimoAudioEstimatorRoundsDocumentedDurationEstimateUpForBudgeting()
    {
        var estimated = AiModelAudioTokenEstimator.TryEstimate(
            AiModelInputCapabilityCatalog.MimoAudioTokenEstimatorId,
            [new AiAudioTokenEstimateInput(32_044, 2 * NoteAsrPlan.SampleRate,
                NoteAudioFormats.RecordingSampleRateHz)], out var tokens);

        Assert.True(estimated);
        Assert.Equal(13L, tokens);
    }

    [Fact]
    public void AudioCallWithoutExecutableTokenEstimatorIsNotPlanned()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var audio = new NoteDerivedAudioInput(0, material.RecordingId, 1, 1, 0,
            $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
            NoteDerivedFixture.Digest([4, 5, 6]), 0, 160, 364,
            "recording-audio-budget.wav");
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            AudioTokenEstimatorId = null
        };

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material) with
        {
            Audio = [audio],
            InputCapabilities = capabilities
        });

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "model_audio_budget_unknown");
        Assert.DoesNotContain(plan.Steps,
            step => step.Kind == NoteDerivedStepKind.AudioBatchEvidence);
    }

    [Fact]
    public void AudioTokensAreAddedToSharedContextBudgetBeforePlanning()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        const long audioBytes = 1024 * 1024;
        var audioSamples = (audioBytes - 44) / 2;
        var audio = new NoteDerivedAudioInput(0, material.RecordingId, 1, 1, 0,
            $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
            NoteDerivedFixture.Digest([4, 5, 6]), 0, audioSamples, audioBytes,
            "recording-audio-context-budget.wav");
        var input = NoteDerivedFixture.Snapshot(material) with { Audio = [audio] };
        var batchPrompt = NoteDerivedPrompts.AudioBatch("audio-batch:0001", 0, 64, [audio], []);
        Assert.True(AiModelTextTokenEstimator.TryEstimate(
            NoteDerivedFixture.SyntheticCapabilities.TextTokenEstimatorId, batchPrompt,
            out var textTokens));
        var audioInputs = new[]
        {
            new AiAudioTokenEstimateInput(audioBytes, audioSamples,
                NoteAudioFormats.RecordingSampleRateHz)
        };
        Assert.True(AiModelAudioTokenEstimator.TryEstimate(
            AiModelInputCapabilityCatalog.MimoAudioTokenEstimatorId, audioInputs,
            out var audioTokens));
        var outputTokens = NoteDerivedFixture.SyntheticCapabilities.EffectiveOutputTokens ??
            NoteDerivedFixture.SyntheticCapabilities.ProviderMaxOutputTokens!.Value;
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            AudioTokenEstimatorId = AiModelInputCapabilityCatalog.MimoAudioTokenEstimatorId,
            ContextWindowTokens = textTokens + outputTokens + audioTokens - 1
        };

        var plan = new NoteDerivedPlanner().Build(input with { InputCapabilities = capabilities });

        Assert.True(textTokens + outputTokens <= capabilities.ContextWindowTokens);
        Assert.True(textTokens + outputTokens + audioTokens > capabilities.ContextWindowTokens);
        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "audio_batch_input_budget");
        Assert.DoesNotContain(plan.Steps,
            step => step.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        Assert.False(plan.InitialCoverage.Complete);
    }

    private static NoteDerivedImageView View(NoteDerivedImageInput image, string id,
        string kind, int x, int y, int regionWidth, int regionHeight,
        int outputWidth, int outputHeight)
    {
        var estimatorId = AiModelInputCapabilityCatalog.MimoImageTokenEstimatorId;
        return image.Views.Single() with
        {
            ViewId = id,
            Kind = kind,
            RegionX = x,
            RegionY = y,
            RegionWidth = regionWidth,
            RegionHeight = regionHeight,
            WidthPixels = outputWidth,
            HeightPixels = outputHeight,
            EstimatedImageTokens = AiModelImageTokenEstimator.Estimate(
                estimatorId, outputWidth, outputHeight)
        };
    }

    [Fact]
    public void OversizedDocumentIsPartitionedIntoContiguousOriginalRangesWithoutTruncation()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var oversized = new string('a', NoteDerivedLimits.MaxSynthesisInputChars) + "UNIQUE_TAIL";
        var snapshot = NoteDerivedFixture.Snapshot(material) with
        {
            NoteMarkdown = oversized,
            TextBlocks = [new(0, Guid.NewGuid(), oversized)],
            DocumentSha256 = NoteDerivedFixture.Digest(Encoding.UTF8.GetBytes(oversized))
        };
        var plan = new NoteDerivedPlanner().Build(snapshot);
        var textSteps = plan.Steps.Where(step => step.Kind == NoteDerivedStepKind.TextEvidence)
            .OrderBy(step => step.Key, StringComparer.Ordinal).ToArray();
        var ranges = textSteps.SelectMany(step => step.TextRanges ?? [])
            .OrderBy(range => range.Start).ToArray();

        Assert.NotEmpty(textSteps);
        Assert.NotEmpty(ranges);
        Assert.Equal(0, ranges[0].Start);
        var nextStart = 0;
        foreach (var range in ranges)
        {
            Assert.Equal(nextStart, range.Start);
            var source = oversized.Substring(range.Start, range.Length);
            Assert.Equal(NoteDerivedFixture.Digest(Encoding.UTF8.GetBytes(source)), range.Sha256);
            nextStart += range.Length;
        }
        Assert.Equal(oversized.Length, nextStart);
        var lastTextStep = textSteps[^1];
        Assert.Contains("UNIQUE_TAIL", NoteDerivedPrompts.TextBatch(
            lastTextStep.Key, plan.Input, lastTextStep.TextRanges!), StringComparison.Ordinal);
        Assert.DoesNotContain(plan.InitialCoverage.Issues,
            issue => issue.Code is "record_input_too_large" or "text_source_manifest_invalid");
        Assert.Equal(new[] { NoteDerivedStepKind.TextEvidence, NoteDerivedStepKind.TextEvidence,
                NoteDerivedStepKind.RecordSynthesis, NoteDerivedStepKind.AnalysisSynthesis },
            plan.Steps.Select(step => step.Kind));
    }

    [Fact]
    public void TextBatchPlanBlocksWithoutRetainingPartialEvidenceWhenStepBudgetCannotCoverDocument()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false, withVisuals: false);
        var markdown = new string('x', 100_000);
        var snapshot = NoteDerivedFixture.Snapshot(material) with
        {
            NoteMarkdown = markdown,
            TextBlocks = [new(0, Guid.NewGuid(), markdown)],
            DocumentSha256 = NoteDerivedFixture.Digest(Encoding.UTF8.GetBytes(markdown)),
            InputCapabilities = NoteDerivedFixture.SyntheticCapabilities with
            {
                ContextWindowTokens = 2_048,
                EffectiveOutputTokens = 128
            }
        };

        var plan = new NoteDerivedPlanner().Build(snapshot);

        Assert.Contains(plan.InitialCoverage.Issues, issue => issue.Code == "text_batch_step_limit");
        Assert.DoesNotContain(plan.Steps, step => step.Kind == NoteDerivedStepKind.TextEvidence);
        Assert.True(plan.Steps.Count <= NoteDerivedLimits.MaxEvidenceSteps);
    }

    [Fact]
    public void TwoSynthesisStepsUseDifferentInstructionsAndIncludeEveryTranscriptReceiptIdentity()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var transcripts = new[]
        {
            new NoteDerivedTranscriptInput(0, 0, material.RecordingId, 1, 1, 5,
                $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
                NoteDerivedFixture.Digest([1, 2, 3]), 0, 160, "Full transcript text", Guid.NewGuid())
        };
        var snapshot = NoteDerivedFixture.Snapshot(material, transcripts: transcripts) with
        {
            StructuredOutput = true
        };
        var record = NoteDerivedPrompts.Record(snapshot, []);
        var analysis = NoteDerivedPrompts.Analysis(snapshot, Guid.NewGuid(), "Validated complete record", []);

        Assert.NotEqual(record, analysis);
        Assert.Contains("Full transcript text", record, StringComparison.Ordinal);
        Assert.Contains(transcripts[0].LogId!.Value.ToString("D"), record, StringComparison.Ordinal);
        Assert.Contains(transcripts[0].SourceSha256, record, StringComparison.Ordinal);
        Assert.Contains("你是多模态笔记总结整理器", record, StringComparison.Ordinal);
        Assert.Contains("你是笔记概览整理器", analysis, StringComparison.Ordinal);
        Assert.Contains("Validated complete record", analysis, StringComparison.Ordinal);
        Assert.Contains("headline、introduction、modules、recommendations", analysis,
            StringComparison.Ordinal);
        Assert.Contains("kind、title、description、priority、due、start、end、timeZoneId、sourceReference、actionReference",
            analysis, StringComparison.Ordinal);
        Assert.Contains("不要输出 stableItemKey", analysis, StringComparison.Ordinal);

        var previousAnalysis = NoteDerivedPrompts.Analysis(snapshot, Guid.NewGuid(),
            "Validated complete record", [], includeRecommendations: false);
        Assert.Contains("字段严格为 headline、introduction、modules。", previousAnalysis,
            StringComparison.Ordinal);
        Assert.DoesNotContain("recommendations", previousAnalysis, StringComparison.Ordinal);
        Assert.Equal("note-derived-prompts-v5",
            NoteDerivedPrompts.PromptVersionForPlan("note-derived-v4"));
        Assert.Equal("note-derived-prompts-v6",
            NoteDerivedPrompts.PromptVersionForPlan("note-derived-v5"));
        Assert.Equal("note-derived-prompts-v8",
            NoteDerivedPrompts.PromptVersionForPlan("note-derived-v10"));
        Assert.False(NoteDerivedPrompts.UsesCompactImageInventory("note-derived-v10"));
        Assert.True(NoteDerivedPrompts.UsesCompactImageInventory(NoteDerivedLimits.PlanVersion));
        Assert.Equal(NoteDerivedPrompts.PromptVersion,
            NoteDerivedPrompts.PromptVersionForPlan(NoteDerivedLimits.PlanVersion));
    }

    [Fact]
    public void CompactImageInventoryKeepsVisionEvidenceAndLegacyPromptRetainsOccurrenceDetails()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var image = NoteDerivedFixture.Image(0, material.PhotoIndex, "Photo",
            NoteDerivedFixture.Digest(NoteDerivedFixture.PhotoBytes),
            NoteDerivedFixture.PhotoBytes.LongLength, "assets/fixture-photo.png") with
        {
            BeforeText = "Text before the source image",
            AfterText = "Text after the source image"
        };
        var snapshot = NoteDerivedFixture.Snapshot(material, [image]);
        var evidenceText = $"视觉证据保留 occurrence={image.Ordinal} | " +
            $"blockId={image.BlockId} | source={image.Path} | " +
            $"derivedSha256={image.View?.Sha256} | " +
            "正文前文：Text before the source image | 正文后文：Text after the source image";
        var evidence = new[]
        {
            new NoteDerivedEvidence("image-batch:0001", Guid.NewGuid(), evidenceText, [image])
        };

        var legacyPrompt = NoteDerivedPrompts.Record(snapshot, evidence);
        var compactPrompt = NoteDerivedPrompts.Record(snapshot, evidence,
            compactImageInventory: true);
        var imageSectionStart = compactPrompt.IndexOf("## 全部图片视觉证据",
            StringComparison.Ordinal);
        var evidenceSectionStart = compactPrompt.IndexOf("### image-batch:0001",
            StringComparison.Ordinal);
        Assert.True(imageSectionStart >= 0 && evidenceSectionStart > imageSectionStart);
        var compactInventory = compactPrompt[imageSectionStart..evidenceSectionStart];

        Assert.Contains("occurrence=0", legacyPrompt, StringComparison.Ordinal);
        Assert.Contains("Text before the source image", legacyPrompt, StringComparison.Ordinal);
        Assert.Contains("Text after the source image", legacyPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("source=assets/fixture-photo.png", compactInventory,
            StringComparison.Ordinal);
        Assert.Contains("按原顺序编号的图片 occurrence", compactPrompt, StringComparison.Ordinal);
        Assert.Contains(evidenceText, compactPrompt, StringComparison.Ordinal);
        Assert.Contains("source=assets/fixture-photo.png", compactPrompt,
            StringComparison.Ordinal);
        Assert.Contains("Text before the source image", compactPrompt, StringComparison.Ordinal);
        Assert.Contains("Text after the source image", compactPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void MultipleAsrSlicesFromOneLongWaveChunkRemainDistinctBySegmentIndexAndOffsets()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var path = $"recordings/{material.RecordingId:D}/s0001-c000001.wav";
        var sha = NoteDerivedFixture.Digest([9, 8, 7]);
        var transcripts = new[]
        {
            new NoteDerivedTranscriptInput(0, 0, material.RecordingId, 1, 1, 5, path, sha,
                0, 960_000, "First minute", Guid.NewGuid()),
            new NoteDerivedTranscriptInput(1, 1, material.RecordingId, 1, 1, 5, path, sha,
                960_000, 42, "Second slice", Guid.NewGuid())
        };
        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material, [], transcripts));

        Assert.DoesNotContain(plan.InitialCoverage.Issues,
            x => x.Code.Contains("duplicate", StringComparison.Ordinal));
        Assert.Equal(2, plan.InitialCoverage.TranscriptSegments);
    }

    [Fact]
    public void AudioContextIsAStableControlledSourceAndDoesNotRequireTranscripts()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var sourcePath = $"recordings/{material.RecordingId:D}/s0001-c000001.wav";
        var audio = new NoteDerivedAudioInput(0, material.RecordingId, 1, 1, 5, sourcePath,
            NoteDerivedFixture.Digest([4, 5, 6]), 0, 160, 364,
            $"recording-{material.RecordingId:D}-s0001-c000001-o000000000000-n160.wav");
        var snapshot = NoteDerivedFixture.Snapshot(material) with { Audio = [audio] };

        var plan = new NoteDerivedPlanner().Build(snapshot);
        var record = NoteDerivedPrompts.Record(snapshot, []);

        Assert.DoesNotContain(plan.InitialCoverage.Issues,
            issue => issue.Code.Contains("asr", StringComparison.Ordinal) ||
                issue.Code.StartsWith("audio_", StringComparison.Ordinal));
        Assert.Contains("服务端固定原始录音上下文", record, StringComparison.Ordinal);
        Assert.Contains(audio.SourceSha256, record, StringComparison.Ordinal);
        Assert.DoesNotContain(sourcePath, record, StringComparison.Ordinal);
    }

    [Fact]
    public void CompleteTextImagesAndRawAudioUseOneMultimodalRecordCallWhenCombinedBudgetFits()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: true, audioSamples: 160);
        var photo = NoteDerivedFixture.Image(0, material.PhotoIndex, "Photo",
            NoteDerivedFixture.Digest(NoteDerivedFixture.PhotoBytes),
            NoteDerivedFixture.PhotoBytes.LongLength, "assets/fixture-photo.png");
        var ink = NoteDerivedFixture.Image(1, material.InkIndex, "InkPreview",
            NoteDerivedFixture.Digest(NoteDerivedFixture.InkBytes),
            NoteDerivedFixture.InkBytes.LongLength, "assets/fixture-ink.png");
        var audio = new NoteDerivedAudioInput(0, material.RecordingId, 1, 1, 5,
            $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
            NoteDerivedFixture.Digest([4, 5, 6]), 0, 160, 364, "recording-source.wav");
        var snapshot = NoteDerivedFixture.Snapshot(material, [photo, ink]) with
        {
            Audio = [audio]
        };

        var plan = new NoteDerivedPlanner().Build(snapshot);

        Assert.Empty(plan.InitialCoverage.Issues);
        var record = Assert.Single(plan.Steps);
        Assert.Equal(NoteDerivedStepKind.RecordSynthesis, record.Kind);
        Assert.Equal(2, record.Images.Count);
        Assert.Single(record.Audio!);
        Assert.True(record.SingleCall);
        Assert.True(record.InputCharacters > material.Markdown.Length);
    }

    [Fact]
    public void CompleteTextOnlyMaterialUsesOneRecordAndOverviewCallWhenBudgetFits()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false, withVisuals: false);

        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material));

        var record = Assert.Single(plan.Steps);
        Assert.Equal(NoteDerivedStepKind.RecordSynthesis, record.Kind);
        Assert.True(record.SingleCall);
        Assert.Contains("overview 对象", NoteDerivedPrompts.Record(
            plan.Input, [], directMultimodal: true), StringComparison.Ordinal);
        Assert.Empty(plan.InitialCoverage.Issues);
    }

    [Fact]
    public void MimoProfileReportsUnknownHostedTextBudgetAndUnsupportedLocalAudioInsteadOfPlanning()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var audio = new NoteDerivedAudioInput(0, material.RecordingId, 1, 1, 5,
            $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
            NoteDerivedFixture.Digest([4, 5, 6]), 0, 160, 364, "recording-source.wav");
        var snapshot = NoteDerivedFixture.Snapshot(material) with
        {
            Audio = [audio],
            InputCapabilities = AiModelInputCapabilityCatalog.Describe(
                AiModelInputCapabilityCatalog.MimoEndpoint, "mimo-v2.6-pro")
        };

        var plan = new NoteDerivedPlanner().Build(snapshot);

        Assert.Empty(plan.Steps);
        Assert.Contains(plan.InitialCoverage.Issues, issue =>
            issue.Code == "model_text_token_estimator_unknown");
        Assert.Contains(plan.InitialCoverage.Issues, issue =>
            issue.Code == "model_audio_url_only");
    }

    [Fact]
    public void AudioContextOverTheSingleCallBudgetBlocksWithoutTruncation()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var audio = new NoteDerivedAudioInput(0, material.RecordingId, 1, 1, 5,
            $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
            NoteDerivedFixture.Digest([4, 5, 6]), 0, NoteDerivedAudioContext.MaxRawBatchBytes / 2,
            NoteDerivedAudioContext.ByteSize(NoteDerivedAudioContext.MaxRawBatchBytes / 2), "recording-over-limit.wav");
        var snapshot = NoteDerivedFixture.Snapshot(material) with
        {
            Audio = [audio],
            InputCapabilities = NoteDerivedFixture.SyntheticCapabilities with
            {
                MaxBase64AudioPayloadBytes = 64L * 1024 * 1024
            }
        };

        var plan = new NoteDerivedPlanner(new NoteDerivedAudioContextOptions
        {
            MaxBatchBytes = 8 * 1024 * 1024
        }).Build(snapshot);

        Assert.Contains(plan.InitialCoverage.Issues, issue => issue.Code == "audio_slice_too_large");
        Assert.Contains("未截断", plan.InitialCoverage.Issues
            .Single(issue => issue.Code == "audio_slice_too_large").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LongAudioSplitsIntoOrderedBatchesAndKeepsOnlyOverlappingTranscripts()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        const long samples = (1024 * 1024 - 44) / 2;
        var audio = Enumerable.Range(0, 9).Select(index => new NoteDerivedAudioInput(
            index, Guid.NewGuid(), 1, 1, index,
            $"recordings/recording-{index:D}.wav",
            NoteDerivedFixture.Digest([(byte)index]), 0, samples,
            NoteDerivedAudioContext.ByteSize(samples),
            $"recording-{index:D}-s0001-c000001-o000000000000-n{samples}.wav")).ToArray();
        var transcripts = audio.Select((slice, index) => new NoteDerivedTranscriptInput(
            index, index, slice.RecordingId, 1, 1, index, slice.Path, slice.SourceSha256,
            0, slice.Samples, $"Transcript only for batch slice {index}", Guid.NewGuid())).ToArray();
        var snapshot = NoteDerivedFixture.Snapshot(material, [], transcripts) with
        {
            Audio = audio
        };

        var plan = new NoteDerivedPlanner(new NoteDerivedAudioContextOptions
        {
            MaxBatchBytes = 8 * 1024 * 1024
        }).Build(snapshot);

        Assert.Empty(plan.InitialCoverage.Issues);
        var batches = plan.Steps.Where(x => x.Kind == NoteDerivedStepKind.AudioBatchEvidence)
            .ToArray();
        Assert.Equal(new[] { "audio-batch:0001", "audio-batch:0002" },
            batches.Select(x => x.Key));
        Assert.Equal(new[] { 8, 1 }, batches.Select(x => x.Audio!.Count));
        Assert.Equal(audio.Select(x => x.Ordinal),
            batches.SelectMany(x => x.Audio!).Select(x => x.Ordinal));
        Assert.All(batches, batch =>
            Assert.True(batch.Audio!.Sum(x => x.SizeBytes) <= NoteDerivedAudioContext.MaxRawBatchBytes));
        Assert.All(batches, batch => Assert.True(batch.MaxOutputCharacters >= 1000));
        var firstPrompt = NoteDerivedPrompts.AudioBatch(batches[0].Key, 0, 2,
            batches[0].Audio!, transcripts.Where(x => batches[0].TranscriptOrdinals!.Contains(x.Ordinal)));
        var secondPrompt = NoteDerivedPrompts.AudioBatch(batches[1].Key, 1, 2,
            batches[1].Audio!, transcripts.Where(x => batches[1].TranscriptOrdinals!.Contains(x.Ordinal)));
        Assert.Contains("Transcript only for batch slice 0", firstPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Transcript only for batch slice 8", firstPrompt,
            StringComparison.Ordinal);
        Assert.Contains("Transcript only for batch slice 8", secondPrompt, StringComparison.Ordinal);

        var record = plan.Steps.Single(x => x.Key == NoteDerivedPrompts.RecordKey);
        Assert.Equal(batches.Select(x => x.Key), record.DependsOn);
        Assert.Empty(record.Audio!);
        Assert.Equal(["audio-batch:0001", "audio-batch:0002"], record.DependsOn);
        Assert.Equal(["record-synthesis"],
            plan.Steps.Single(x => x.Key == NoteDerivedPrompts.AnalysisKey).DependsOn);
    }

    [Fact]
    public void AudioBatchSplitKeepsTheExactPerBatchBudgetAndSingleCallBoundary()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        const long samples = (1024 * 1024 - 44) / 2;
        NoteDerivedAudioInput Slice(int index) => new(
            index, Guid.NewGuid(), 1, 1, index,
            $"recordings/recording-{index:D}.wav",
            NoteDerivedFixture.Digest([(byte)index]), index * samples, samples,
            NoteDerivedAudioContext.ByteSize(samples),
            $"recording-{index:D}-s0001-c000001-o{index * samples:D012}-n{samples}.wav");
        var options = new NoteDerivedAudioContextOptions { MaxBatchBytes = 2 * 1024 * 1024 };

        var split = new NoteDerivedPlanner(options).Build(
            NoteDerivedFixture.Snapshot(material) with { Audio = [Slice(0), Slice(1), Slice(2)] });
        var batches = split.Steps.Where(step =>
            step.Kind == NoteDerivedStepKind.AudioBatchEvidence).ToArray();
        Assert.Empty(split.InitialCoverage.Issues);
        Assert.Equal(2, batches.Length);
        Assert.Equal(2, batches[0].Audio!.Count);
        Assert.Equal(2 * 1024 * 1024, batches[0].Audio!.Sum(x => x.SizeBytes));
        Assert.Single(batches[1].Audio!);

        var single = new NoteDerivedPlanner(options).Build(
            NoteDerivedFixture.Snapshot(material) with { Audio = [Slice(0), Slice(1)] });
        Assert.Empty(single.InitialCoverage.Issues);
        Assert.DoesNotContain(single.Steps, step =>
            step.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        var record = single.Steps.Single(step => step.Key == NoteDerivedPrompts.RecordKey);
        Assert.Equal(2, record.Audio!.Count);
        Assert.Equal(2 * 1024 * 1024, record.Audio!.Sum(x => x.SizeBytes));
    }

    [Fact]
    public void AudioBatchLimitAllowsExactlyTheConfiguredBatchCount()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        const long samples = (1024 * 1024 - 44) / 2;
        NoteDerivedAudioInput Slice(int index) => new(
            index, Guid.NewGuid(), 1, 1, index,
            $"recordings/recording-{index:D}.wav",
            NoteDerivedFixture.Digest([(byte)(index % 251)]), index * samples, samples,
            NoteDerivedAudioContext.ByteSize(samples),
            $"recording-{index:D}-s0001-c000001-o{index * samples:D012}-n{samples}.wav");
        var options = new NoteDerivedAudioContextOptions
        {
            MaxTotalBytes = NoteDerivedAudioContextOptions.HardMaxTotalBytes,
            MaxBatches = NoteDerivedAudioContextOptions.DefaultMaxBatches,
            MaxBatchBytes = 8 * 1024 * 1024
        };

        var exact = new NoteDerivedPlanner(options).Build(NoteDerivedFixture.Snapshot(material)
            with { Audio = Enumerable.Range(0, 256).Select(Slice).ToArray() });
        Assert.DoesNotContain(exact.InitialCoverage.Issues,
            issue => issue.Code == "audio_batch_limit");
        Assert.Equal(NoteDerivedAudioContextOptions.DefaultMaxBatches,
            exact.Steps.Count(step => step.Kind == NoteDerivedStepKind.AudioBatchEvidence));

        var over = new NoteDerivedPlanner(options).Build(NoteDerivedFixture.Snapshot(material)
            with { Audio = Enumerable.Range(0, 257).Select(Slice).ToArray() });
        Assert.Contains(over.InitialCoverage.Issues,
            issue => issue.Code == "audio_batch_limit");
        Assert.DoesNotContain(over.Steps, step =>
            step.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        Assert.False(over.InitialCoverage.Complete);
    }

    [Fact]
    public void TotalBudgetAndBatchLimitBlockBeforeAnyProviderCall()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        const long samples = (1024 * 1024 - 44) / 2;
        var audio = Enumerable.Range(0, 9).Select(index => new NoteDerivedAudioInput(
            index, Guid.NewGuid(), 1, 1, index,
            $"recordings/recording-{index:D}.wav",
            NoteDerivedFixture.Digest([(byte)index]), 0, samples,
            NoteDerivedAudioContext.ByteSize(samples),
            $"recording-{index:D}.wav")).ToArray();
        var options = new NoteDerivedAudioContextOptions
        {
            MaxTotalBytes = 8 * 1024 * 1024,
            MaxBatches = 1,
            MaxBatchBytes = 8 * 1024 * 1024
        };

        var plan = new NoteDerivedPlanner(options).Build(
            NoteDerivedFixture.Snapshot(material) with { Audio = audio });

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "audio_total_budget_exceeded");
        Assert.Contains(plan.InitialCoverage.Issues, issue => issue.Code == "audio_batch_limit");
        Assert.DoesNotContain(plan.Steps, step =>
            step.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        Assert.False(plan.InitialCoverage.Complete);
    }

    [Fact]
    public void AudioBatchAndTotalByteBudgetsAllowTheExactBoundaryAndBlockOneByteOver()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        const long samples = (1024 * 1024 - 44) / 2;
        var audio = Enumerable.Range(0, 9).Select(index => new NoteDerivedAudioInput(
            index, Guid.NewGuid(), 1, 1, index,
            $"recordings/recording-{index:D}.wav",
            NoteDerivedFixture.Digest([(byte)index]), 0, samples,
            NoteDerivedAudioContext.ByteSize(samples),
            $"recording-{index:D}.wav")).ToArray();
        var snapshot = NoteDerivedFixture.Snapshot(material) with { Audio = audio };

        var exact = new NoteDerivedAudioContextOptions
        {
            MaxBatchBytes = 1024 * 1024,
            MaxBatches = 9,
            MaxTotalBytes = 9L * 1024 * 1024
        };
        var exactPlan = new NoteDerivedPlanner(exact).Build(snapshot);
        Assert.Empty(exactPlan.InitialCoverage.Issues);
        var exactBatches = exactPlan.Steps
            .Where(step => step.Kind == NoteDerivedStepKind.AudioBatchEvidence)
            .ToArray();
        Assert.Equal(9, exactBatches.Length);
        Assert.All(exactBatches, batch =>
            Assert.Equal(1024L * 1024, batch.Audio!.Sum(item => item.SizeBytes)));
        Assert.Equal(9L * 1024 * 1024,
            exactBatches.SelectMany(batch => batch.Audio!).Sum(item => item.SizeBytes));

        var oneBatchOver = new NoteDerivedAudioContextOptions
        {
            MaxBatchBytes = 1024 * 1024,
            MaxBatches = 8,
            MaxTotalBytes = 9L * 1024 * 1024
        };
        var batchOverPlan = new NoteDerivedPlanner(oneBatchOver).Build(snapshot);
        Assert.Contains(batchOverPlan.InitialCoverage.Issues,
            issue => issue.Code == "audio_batch_limit");
        Assert.DoesNotContain(batchOverPlan.Steps,
            step => step.Kind == NoteDerivedStepKind.AudioBatchEvidence);

        var oneByteOver = new NoteDerivedAudioContextOptions
        {
            MaxBatchBytes = 1024 * 1024,
            MaxBatches = 9,
            MaxTotalBytes = 9L * 1024 * 1024 - 1
        };
        var totalOverPlan = new NoteDerivedPlanner(oneByteOver).Build(snapshot);
        Assert.Contains(totalOverPlan.InitialCoverage.Issues,
            issue => issue.Code == "audio_total_budget_exceeded");
    }

    [Fact]
    public void AudioEvidenceBudgetBelowThePerBatchFloorBlocksWithoutTruncation()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var audio = Enumerable.Range(0, 2).Select(index => new NoteDerivedAudioInput(
            index, Guid.NewGuid(), 1, 1, index, $"recordings/recording-{index:D}.wav",
            NoteDerivedFixture.Digest([(byte)index]), 0, 200_000,
            NoteDerivedAudioContext.ByteSize(200_000), $"recording-{index:D}.wav")).ToArray();
        var oversized = new string('a', NoteDerivedLimits.MaxSynthesisInputChars - 2_000);
        var snapshot = NoteDerivedFixture.Snapshot(material) with
        {
            NoteMarkdown = oversized,
            TextBlocks = [new(0, Guid.NewGuid(), oversized)],
            Audio = audio
        };

        var plan = new NoteDerivedPlanner(new NoteDerivedAudioContextOptions
        {
            MaxBatchBytes = 500_000
        }).Build(snapshot);

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "audio_evidence_budget_insufficient");
        Assert.False(plan.InitialCoverage.Complete);
    }

    [Fact]
    public void SliceAboveTheConfiguredBatchBudgetBlocksInsteadOfGrowingTheBatch()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var audio = new NoteDerivedAudioInput(0, Guid.NewGuid(), 1, 1, 0,
            "recordings/recording-0.wav", NoteDerivedFixture.Digest([7]), 0, 200_000,
            NoteDerivedAudioContext.ByteSize(200_000), "recording-0.wav");
        var plan = new NoteDerivedPlanner(new NoteDerivedAudioContextOptions
        {
            MaxBatchBytes = 200_000
        }).Build(NoteDerivedFixture.Snapshot(material) with { Audio = [audio] });

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "audio_batch_slice_too_large");
        Assert.DoesNotContain(plan.Steps, step =>
            step.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        Assert.False(plan.InitialCoverage.Complete);
    }

    [Fact]
    public void SingleSliceAboveTheSingleCallLimitBlocksWithoutDividingByZero()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        const long samples = (NoteDerivedAudioContext.MaxRawBatchBytes - 44) / 2 + 1;
        var audio = new NoteDerivedAudioInput(0, Guid.NewGuid(), 1, 1, 0,
            "recordings/recording-0.wav", NoteDerivedFixture.Digest([7]), 0,
            samples, NoteDerivedAudioContext.ByteSize(samples),
            "recording-0.wav");

        var plan = new NoteDerivedPlanner().Build(
            NoteDerivedFixture.Snapshot(material) with
            {
                Audio = [audio],
                InputCapabilities = NoteDerivedFixture.SyntheticCapabilities with
                {
                    MaxBase64AudioPayloadBytes = 64L * 1024 * 1024
                }
            });

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "audio_slice_too_large");
        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "audio_batch_no_valid_slices");
        Assert.DoesNotContain(plan.Steps,
            step => step.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        Assert.False(plan.InitialCoverage.Complete);
    }

    [Fact]
    public void KnownProviderAudioPayloadLimitReportsOversizedSliceWithoutUnknownCapabilityIssue()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var audio = new NoteDerivedAudioInput(0, material.RecordingId, 1, 1, 5,
            $"recordings/{material.RecordingId:D}/s0001-c000001.wav",
            NoteDerivedFixture.Digest([4, 5, 6]), 0, 160,
            NoteDerivedAudioContext.ByteSize(160), "recording-fixture.wav");
        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            MaxBase64AudioPayloadBytes = 100
        };

        var plan = new NoteDerivedPlanner().Build(
            NoteDerivedFixture.Snapshot(material) with
            {
                Audio = [audio],
                InputCapabilities = capabilities
            });

        Assert.Contains(plan.InitialCoverage.Issues, issue =>
            issue.Code == "audio_slice_too_large");
        Assert.DoesNotContain(plan.InitialCoverage.Issues, issue =>
            issue.Code == "model_audio_budget_unknown");
        Assert.DoesNotContain(plan.Steps, step =>
            step.Kind == NoteDerivedStepKind.AudioBatchEvidence);
    }

    [Fact]
    public void TranscriptSpanningTwoBatchesIsAttachedToExactlyOneBatch()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        const long samples = (1024 * 1024 - 44) / 2;
        var recordingId = Guid.NewGuid();
        var sha = NoteDerivedFixture.Digest([3, 1, 4]);
        var path = $"recordings/{recordingId:D}/s0001-c000001.wav";
        var audio = Enumerable.Range(0, 9).Select(index => new NoteDerivedAudioInput(
            index, recordingId, 1, 1, 5, path, sha, index * samples, samples,
            NoteDerivedAudioContext.ByteSize(samples),
            $"recording-{index:D}-s0001-c000001-o{index * samples:D012}-n{samples}.wav")).ToArray();
        var spanning = new NoteDerivedTranscriptInput(0, 0, recordingId, 1, 1, 5, path, sha,
            7 * samples + samples / 2, samples * 2, "Transcript spanning the batch boundary",
            Guid.NewGuid());

        var plan = new NoteDerivedPlanner(new NoteDerivedAudioContextOptions
        {
            MaxBatchBytes = 8 * 1024 * 1024
        }).Build(NoteDerivedFixture.Snapshot(material, [], [spanning]) with
        {
            Audio = audio
        });

        Assert.Empty(plan.InitialCoverage.Issues);
        var batches = plan.Steps.Where(step =>
            step.Kind == NoteDerivedStepKind.AudioBatchEvidence).ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Equal(1, batches.Sum(batch =>
            batch.TranscriptOrdinals!.Count(ordinal => ordinal == spanning.Ordinal)));
        Assert.Contains(0, batches[0].TranscriptOrdinals!);
        Assert.DoesNotContain(0, batches[1].TranscriptOrdinals!);
        var prompts = batches.Select((batch, index) => NoteDerivedPrompts.AudioBatch(
            batch.Key, index, batches.Length, batch.Audio!,
            batch.TranscriptOrdinals!.Contains(0) ? [spanning] : [])).ToArray();
        Assert.Single(prompts, prompt =>
            prompt.Contains("Transcript spanning the batch boundary", StringComparison.Ordinal));
    }

    [Fact]
    public void ImageEvidenceIsReservedBeforeAudioBatchProviderCalls()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var images = Enumerable.Range(0, 16)
            .Select(index => NoteDerivedFixture.Image(index, index + 2,
                index % 2 == 0 ? "Photo" : "InkPreview",
                NoteDerivedFixture.Digest([(byte)index]), 8_000_000)).ToArray();
        var audio = Enumerable.Range(0, 2).Select(index => new NoteDerivedAudioInput(
            index, Guid.NewGuid(), 1, 1, index, $"recordings/recording-{index:D}.wav",
            NoteDerivedFixture.Digest([(byte)(index + 10)]), 0, 200_000,
            NoteDerivedAudioContext.ByteSize(200_000), $"recording-{index:D}.wav")).ToArray();

        var capabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            EffectiveOutputTokens = 4_096,
            ContextWindowTokens = NoteDerivedFixture.SyntheticImageEvidenceContextWindowTokens
        };
        var plan = new NoteDerivedPlanner(new NoteDerivedAudioContextOptions
        {
            MaxBatchBytes = 500_000
        }).Build(NoteDerivedFixture.Snapshot(material, images) with
        {
            Audio = audio,
            InputCapabilities = capabilities
        });

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "audio_evidence_budget_insufficient");
        Assert.DoesNotContain(plan.Steps,
            step => step.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        Assert.False(plan.InitialCoverage.Complete);
    }

    [Fact]
    public void TranscriptOutsideEveryAudioBatchBlocksInsteadOfBeingSilentlyOmitted()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var audio = Enumerable.Range(0, 2).Select(index => new NoteDerivedAudioInput(
            index, Guid.NewGuid(), 1, 1, index, $"recordings/recording-{index:D}.wav",
            NoteDerivedFixture.Digest([(byte)(index + 1)]), 0, 200_000,
            NoteDerivedAudioContext.ByteSize(200_000), $"recording-{index:D}.wav")).ToArray();
        var orphan = new NoteDerivedTranscriptInput(0, 0, Guid.NewGuid(), 1, 1, 0,
            "recordings/orphan.wav", NoteDerivedFixture.Digest([9]), 0, 200_000,
            "orphan transcript", Guid.NewGuid());
        var plan = new NoteDerivedPlanner(new NoteDerivedAudioContextOptions
        {
            MaxBatchBytes = 500_000
        }).Build(NoteDerivedFixture.Snapshot(material, [], [orphan]) with { Audio = audio });

        Assert.Contains(plan.InitialCoverage.Issues,
            issue => issue.Code == "audio_transcript_unassigned");
        Assert.DoesNotContain(plan.Steps, step =>
            step.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        Assert.False(plan.InitialCoverage.Complete);
    }

    [Theory]
    [InlineData(0, 1, 1, 8 * 1024 * 1024)]
    [InlineData(1, 0, 1, 8 * 1024 * 1024)]
    [InlineData(1, 1, 0, 8 * 1024 * 1024)]
    [InlineData(1, 65, 1, 8 * 1024 * 1024)]
    [InlineData(1, 1, 5, 8 * 1024 * 1024)]
    [InlineData(1, 1, 1, 9 * 1024 * 1024)]
    public void AudioBatchOptionsRejectValuesOutsideHardCaps(
        long totalBytes, int batches, int parallel, int batchBytes)
    {
        var options = new NoteDerivedAudioContextOptions
        {
            MaxTotalBytes = totalBytes,
            MaxBatches = batches,
            MaxParallelCalls = parallel,
            MaxBatchBytes = batchBytes
        };

        Assert.False(options.IsValid());
    }
}
