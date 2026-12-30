using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteAudioFormatTests
{
    [Fact]
    public void Legacy_chunks_without_format_remain_wav()
    {
        var chunk = Chunk("""{"segment":1,"index":1,"samples":1600}""");

        Assert.Equal(NoteAudioFormat.Wav, NoteAudioFormats.Parse(chunk));
        Assert.Equal(".wav", NoteAudioFormats.Extension(NoteAudioFormat.Wav));
        Assert.Equal("audio/wav", NoteAudioFormats.MimeType(NoteAudioFormat.Wav));
        Assert.True(NoteAudioFormats.HasValidDeclaredSize(NoteAudioFormat.Wav, 44 + 1600 * 2, 1600));
        Assert.False(NoteAudioFormats.HasValidDeclaredSize(NoteAudioFormat.Wav, 44 + 1600 * 2 + 1, 1600));
    }

    [Theory]
    [InlineData("""{"format":"wav"}""", "wav")]
    [InlineData("""{"mimeType":"audio/x-wav"}""", "wav")]
    [InlineData("""{"mimeType":"audio/wav; codecs=1"}""", "wav")]
    [InlineData("""{"format":"opus"}""", "opus")]
    [InlineData("""{"format":"OPUS"}""", "opus")]
    [InlineData("""{"mimeType":"audio/ogg"}""", "opus")]
    [InlineData("""{"mimeType":"audio/ogg; codecs=opus"}""", "opus")]
    [InlineData("""{"mimeType":"audio/opus"}""", "opus")]
    [InlineData("""{"format":"opus","mimeType":"audio/ogg"}""", "opus")]
    [InlineData("""{"mimeType":"audio/ogg; codecs=\"opus\"; rate=48000"}""", "opus")]
    [InlineData("""{"mimeType":"audio/wav; codecs=\"pcm_s16le\""}""", "wav")]
    public void Explicit_wav_and_opus_formats_are_recognized(string json, string expected)
    {
        Assert.Equal(expected, NoteAudioFormats.Parse(Chunk(json)).ToString().ToLowerInvariant());
    }

    [Theory]
    [InlineData("""{"format":"mp3"}""")]
    [InlineData("""{"format":"ogg"}""")]
    [InlineData("""{"mimeType":"audio/mpeg"}""")]
    [InlineData("""{"format":"wav","mimeType":"audio/ogg"}""")]
    [InlineData("""{"format":"opus","mimeType":"audio/wav"}""")]
    [InlineData("""{"format":42}""")]
    [InlineData("""{"mimeType":true}""")]
    [InlineData("""{"mimeType":"audio/ogg; codecs=mp3"}""")]
    [InlineData("""{"mimeType":"audio/ogg; codecs=opus,opus"}""")]
    [InlineData("""{"mimeType":"audio/wav; codecs=opus"}""")]
    [InlineData("""{"mimeType":"audio/ogg; codecs=\"x"}""")]
    [InlineData("""{"mimeType":"audio/ogg; =opus"}""")]
    [InlineData("""{"mimeType":"audio/ogg; codecs"}""")]
    [InlineData("""{"mimeType":"audio/ogg; codecs=\"opus"}""")]
    [InlineData("""{"mimeType":"audio/ogg; codecs=opus; codecs=opus"}""")]
    [InlineData("""{"mimeType":"audio/ogg; code cs=opus"}""")]
    [InlineData("""{"mimeType":"audio/ogg; codecs=opus;"}""")]
    public void Unknown_or_conflicting_formats_are_rejected(string json)
    {
        var error = Assert.Throws<DomainException>(() => NoteAudioFormats.Parse(Chunk(json)));
        Assert.Equal(40001, error.ErrorCode);
    }

    [Fact]
    public void Mime_type_length_and_format_length_are_bounded()
    {
        var longMime = new string('a', NoteAudioFormats.MaxMimeCharacters + 1);
        var mime = Assert.Throws<DomainException>(() =>
            NoteAudioFormats.Parse(Chunk(JsonSerializer.Serialize(new { mimeType = longMime }))));
        Assert.Equal(40001, mime.ErrorCode);
        var longFormat = new string('o', 17);
        var format = Assert.Throws<DomainException>(() =>
            NoteAudioFormats.Parse(Chunk(JsonSerializer.Serialize(new { format = longFormat }))));
        Assert.Equal(40001, format.ErrorCode);
    }

    [Fact]
    public void Opus_size_and_extension_boundaries_are_explicit()
    {
        Assert.Equal(".opus", NoteAudioFormats.Extension(NoteAudioFormat.Opus));
        Assert.Equal("audio/ogg", NoteAudioFormats.MimeType(NoteAudioFormat.Opus));
        Assert.True(NoteAudioFormats.HasValidDeclaredSize(NoteAudioFormat.Opus, 1, 1));
        Assert.True(NoteAudioFormats.HasValidDeclaredSize(NoteAudioFormat.Opus,
            NoteAudioFormats.MaxOpusFileBytes, 1));
        Assert.False(NoteAudioFormats.HasValidDeclaredSize(NoteAudioFormat.Opus,
            NoteAudioFormats.MaxOpusFileBytes + 1, 1));
        Assert.False(NoteAudioFormats.HasValidDeclaredSize(NoteAudioFormat.Opus, 480, 0));
    }

    [Fact]
    public void Existing_twenty_thousand_file_cap_is_not_lowered()
    {
        Assert.Equal(20_000, new NoteMaterialUploadOptions().MaxFiles);
    }

    [Fact]
    public void Tiny_fixture_is_a_complete_mono_opus_stream_with_exact_16k_samples()
    {
        var bytes = TinyOpus();
        Assert.Equal(480, bytes.Length);

        Validate(bytes, 1600);
        var hasValidSize = NoteAudioFormats.HasValidDeclaredSize(NoteAudioFormat.Opus,
            bytes.Length, 1600);
        Assert.True(hasValidSize);
    }

    [Fact]
    public void Ogg_validation_rejects_truncation_stereo_missing_eos_and_wrong_sample_count()
    {
        AssertRejected([], 1600);
        AssertRejected(TinyOpus()[..^1], 1600);
        AssertRejected(new byte[128], 1600);

        var stereo = TinyOpus();
        var body = 27 + stereo[26];
        stereo[body + 9] = 2;
        AssertRejected(stereo, 1600);

        var noEos = TinyOpus();
        var lastPage = noEos.AsSpan().LastIndexOf("OggS"u8);
        Assert.True(lastPage >= 0);
        noEos[lastPage + 5] = (byte)(noEos[lastPage + 5] & 0xFB);
        AssertRejected(noEos, 1600);

        AssertRejected(TinyOpus(), 1599);
        AssertRejected(TinyOpus(), 1601);
    }

    [Fact]
    public void Ogg_validation_accepts_mono_mapping_family_zero_and_one()
    {
        Validate(OggOpusTestData.Valid(1600), 1600);
        Validate(OggOpusTestData.Valid(1600, family: 1), 1600);

        var family0 = TinyOpus();
        var family1 = OggOpusTestData.TinyFamily1Opus();
        Validate(family0, 1600);
        Validate(family1, 1600);
        Assert.Equal(1, family0[26]);
        Assert.Equal(19, family0[27]);
        Assert.Equal(1, family1[26]);
        Assert.Equal(22, family1[27]);
        var family1Head = 27 + family1[26];
        Assert.Equal(1, family1[family1Head + 18]);
        Assert.Equal(1, family1[family1Head + 19]);
        Assert.Equal(0, family1[family1Head + 20]);
        Assert.Equal(0, family1[family1Head + 21]);
    }

    [Fact]
    public void Ogg_timing_metadata_tracks_pre_skip_granule_and_packet_tail_padding()
    {
        var stream = OggOpusTestData.Timed();

        var info = NoteOggOpus.Validate(stream, 1_600, requireTimingMetadata: true);

        Assert.Equal(312, info.PreSkip48kSamples);
        Assert.Equal(48_000U, info.InputSampleRateHz);
        Assert.Equal(5_112UL, info.GranulePosition48kSamples);
        Assert.Equal(648UL, info.TailPadding48kSamples);
    }

    [Fact]
    public void Ogg_timing_metadata_rejects_tail_padding_longer_than_one_packet()
    {
        const uint serial = 0x12345678;
        var packets = Enumerable.Repeat(new byte[] { 0x08, 0x00 }, 7);
        var stream = OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 1, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.PageWithPackets(0x04, serial, 2, 840, packets.ToArray())
        ]);

        AssertRejected(stream, 176, requireTimingMetadata: true);
    }

    [Fact]
    public void Provider_audio_identity_preserves_a_complete_single_file_ogg()
    {
        var step = Assert.Single(NoteAsrPlan.Build(Version((960_000, "opus")), 960_000));

        Assert.Equal("ogg", NoteAsrProviderAudioReader.FormatForRange(step, 0, step.Samples));
        Assert.Equal(NoteAsrPlan.OriginalOggProviderAudioDecoderVersion,
            NoteAsrProviderAudioReader.DecoderVersionForRange(step, 0, step.Samples));
        Assert.Null(NoteAsrProviderAudioReader.FormatForRange(step, 1, step.Samples - 1));
        Assert.True(NoteAsrProviderAudioReader.MatchesPersistedAdaptiveProviderAudio(step, 0,
            step.Samples, NoteAsrPlan.ProviderAudioFormat,
            NoteAsrPlan.DecoderVersionFor(NoteAsrPlan.ToSourceSpans(step))));
    }

    [Fact]
    public void Provider_audio_identity_rejects_partial_cross_file_and_mixed_opus_ranges()
    {
        var crossFile = Assert.Single(NoteAsrPlan.Build(Version(
            (480_000, "opus"), (480_000, "opus")), 960_000));
        var mixed = Assert.Single(NoteAsrPlan.Build(Version(
            (480_000, "opus"), (480_000, "wav")), 960_000));

        Assert.Null(NoteAsrProviderAudioReader.FormatForRange(crossFile, 0, crossFile.Samples));
        Assert.Null(NoteAsrProviderAudioReader.FormatForRange(mixed, 0, mixed.Samples));
        Assert.Null(NoteAsrProviderAudioReader.FormatForRange(
            Assert.Single(NoteAsrPlan.Build(Version((960_000, "opus")), 960_000)), 0, 480_000));
    }

    [Fact]
    public void Ogg_validation_accepts_multipage_tags_streamed_at_structural_boundaries()
    {
        var vendorSplit = OggOpusTestData.OpusTags(new string('v', 300),
            new string('c', 233), new string('d', 100));
        Assert.Equal(657, vendorSplit.Length);
        var vendorSplitStream = TagsStream(vendorSplit, 255, 510);
        Validate(vendorSplitStream, 1600);
        ValidateStreaming(vendorSplitStream, 64 * 1024, 1600);
        ValidateStreaming(vendorSplitStream, 7, 1600);

        // The comment count field starts at 252 and is split across the 255-byte page boundary.
        var countSplit = OggOpusTestData.OpusTags(new string('v', 240), "x");
        Assert.Equal(261, countSplit.Length);
        var countSplitStream = TagsStream(countSplit, 255);
        Validate(countSplitStream, 1600);
        ValidateStreaming(countSplitStream, 64 * 1024, 1600);

        // The second comment length field starts at 253 and is split across the page boundary.
        var lengthSplit = OggOpusTestData.OpusTags("", new string('a', 233), new string('b', 10));
        Assert.Equal(267, lengthSplit.Length);
        var lengthSplitStream = TagsStream(lengthSplit, 255);
        Validate(lengthSplitStream, 1600);
        ValidateStreaming(lengthSplitStream, 64 * 1024, 1600);

        var emptyVendor = TagsStream(OggOpusTestData.OpusTags(""));
        Validate(emptyVendor, 1600);
        var emptyComment = TagsStream(OggOpusTestData.OpusTags("v", ""));
        Validate(emptyComment, 1600);
    }

    [Fact]
    public void Ogg_validation_streams_maximum_page_and_64k_boundaries()
    {
        const uint serial = 0x12345678;
        var maximumPage = new byte[255 * 255 + 10];
        Array.Fill(maximumPage, (byte)0x42);
        var maximumPageStream = OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 1, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.PageWithLacing(0, serial, 2, ulong.MaxValue,
                Enumerable.Repeat((byte)255, 255).ToArray(), maximumPage[..(255 * 255)]),
            OggOpusTestData.PageWithLacing(0x01 | 0x04, serial, 3, 5112, [10],
                maximumPage[(255 * 255)..])
        ]);
        Assert.Equal(NoteOggOpus.MaxPageBytes, 27 + 255 + 255 * 255);
        Validate(maximumPageStream, 1600);
        ValidateStreaming(maximumPageStream, 64 * 1024, 1600);
        ValidateStreaming(maximumPageStream, 4096, 1600);

        // A packet whose length is an exact multiple of 255 is terminated by a zero lacing
        // value on the next page. The continuation page must not reset the accumulated size.
        var exactMultiple = OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 1, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.PageWithLacing(0, serial, 2, ulong.MaxValue, [255], new byte[255]),
            OggOpusTestData.PageWithLacing(0x01 | 0x04, serial, 3, 5112, [0], [])
        ]);
        Validate(exactMultiple, 1600);
        ValidateStreaming(exactMultiple, 64 * 1024, 1600);
    }

    [Fact]
    public void Ogg_validation_rejects_half_packets_bad_continuation_and_malicious_lacing()
    {
        const uint serial = 0x12345678;
        var head = OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead());
        var tags = OggOpusTestData.Page(0, serial, 1, 0, OggOpusTestData.OpusTags());
        var audio = OggOpusTestData.Page(0x04, serial, 2, 5112, OggOpusTestData.AudioPacket());

        AssertRejected(OggOpusTestData.Concat([
            head, tags,
            OggOpusTestData.PageWithLacing(0x04, serial, 2, 5112, [255], new byte[255])
        ]), 1600);

        AssertRejected(OggOpusTestData.Concat([
            head, tags,
            OggOpusTestData.PageWithLacing(0x01 | 0x04, serial, 2, 5112, [3],
                OggOpusTestData.AudioPacket())
        ]), 1600);

        var maximumPage = OggOpusTestData.PageWithLacing(0, serial, 2, ulong.MaxValue,
            Enumerable.Repeat((byte)255, 255).ToArray(), new byte[255 * 255]);
        AssertRejected(OggOpusTestData.Concat([
            head, tags, maximumPage,
            OggOpusTestData.PageWithLacing(0x04, serial, 3, 5112, [10], new byte[10])
        ]), 1600);
        AssertRejected(OggOpusTestData.Concat([
            head, tags, maximumPage[..^1]
        ]), 1600);

        AssertRejected(OggOpusTestData.Concat([
            OggOpusTestData.PageWithLacing(0x02, serial, 0, 0, [19, 0],
                OggOpusTestData.OpusHead()),
            tags, audio
        ]), 1600);
        AssertRejected(OggOpusTestData.Concat([
            OggOpusTestData.PageWithLacing(0x02, serial, 0, 1, [19], OggOpusTestData.OpusHead()),
            tags, audio
        ]), 1600);
        AssertRejected(OggOpusTestData.Concat([
            OggOpusTestData.PageWithLacing(0x02, serial, 0, 0, [255], new byte[255]),
            tags, audio
        ]), 1600);

        var multipageTags = OggOpusTestData.OpusTags(new string('v', 200), new string('c', 100));
        AssertRejected(OggOpusTestData.Concat([
            head,
            OggOpusTestData.PageWithLacing(0, serial, 1, ulong.MaxValue, [255], multipageTags[..255]),
            OggOpusTestData.PageWithLacing(0x04, serial, 2, 5112, [65, 3],
                OggOpusTestData.Concat([multipageTags[255..], OggOpusTestData.AudioPacket()]))
        ]), 1600);
        AssertRejected(OggOpusTestData.Concat([
            head,
            OggOpusTestData.PageWithLacing(0, serial, 1, 0, [255], multipageTags[..255]),
            OggOpusTestData.PageWithLacing(0x01 | 0x04, serial, 2, 0, [65], multipageTags[255..])
        ]), 1600);
        AssertRejected(OggOpusTestData.Concat([
            head,
            OggOpusTestData.PageWithLacing(0, serial, 1, ulong.MaxValue, [255], multipageTags[..255]),
            OggOpusTestData.PageWithLacing(0x01, serial, 2, ulong.MaxValue, [65], multipageTags[255..]),
            OggOpusTestData.Page(0x04, serial, 3, 5112, OggOpusTestData.AudioPacket())
        ]), 1600);
        AssertRejected(OggOpusTestData.Concat([
            head,
            OggOpusTestData.PageWithLacing(0, serial, 1, ulong.MaxValue, [255], multipageTags[..255]),
            OggOpusTestData.PageWithLacing(0x04, serial, 2, 0, [65], multipageTags[255..])
        ]), 1600);

        AssertRejected(OggOpusTestData.Concat([
            head, tags,
            OggOpusTestData.PageWithLacing(0x04, serial, 2, 5112, [0], [])
        ]), 1600);
        AssertRejected(OggOpusTestData.Concat([
            head, tags,
            OggOpusTestData.PageWithLacing(0x04, serial, 2, ulong.MaxValue, [3],
                OggOpusTestData.AudioPacket())
        ]), 1600);
        AssertRejected(OggOpusTestData.Concat([
            head, tags,
            OggOpusTestData.PageWithLacing(0, serial, 2, 0, [255], new byte[255])
        ]), 1600);

        AssertRejected(OggOpusTestData.Concat([
            head,
            OggOpusTestData.PageWithLacing(0, serial, 1, ulong.MaxValue, [], []),
            OggOpusTestData.PageWithLacing(0, serial, 2, 0, [65], OggOpusTestData.OpusTags()),
            OggOpusTestData.Page(0x04, serial, 3, 5112, OggOpusTestData.AudioPacket())
        ]), 1600);
    }

    [Fact]
    public void Ogg_validation_enforces_zero_segment_granule_eos_and_monotonic_audio_granule()
    {
        const uint serial = 0x12345678;
        var head = OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead());
        var tags = OggOpusTestData.Page(0, serial, 1, 0, OggOpusTestData.OpusTags());
        var audio = OggOpusTestData.Page(0, serial, 2, 5112, OggOpusTestData.AudioPacket());
        var eos = OggOpusTestData.Page(0x04, serial, 3, 5112, OggOpusTestData.AudioPacket());

        AssertRejected(OggOpusTestData.Concat([
            head, tags, audio,
            OggOpusTestData.PageWithLacing(0, serial, 3, 0, [], []),
            OggOpusTestData.Page(0x04, serial, 4, 5112, OggOpusTestData.AudioPacket())
        ]), 1600);
        Validate(OggOpusTestData.Concat([
            head, tags, audio,
            OggOpusTestData.PageWithLacing(0, serial, 3, ulong.MaxValue, [], []),
            OggOpusTestData.Page(0x04, serial, 4, 5112, OggOpusTestData.AudioPacket())
        ]), 1600);
        AssertRejected(OggOpusTestData.Concat([
            head, tags, audio,
            OggOpusTestData.PageWithLacing(0x04, serial, 3, ulong.MaxValue, [], [])
        ]), 1600);

        // The last granule still maps to the declared 1,600 samples, but it is lower than the
        // first audio page's granule, so a decoder would see a non-monotonic timestamp.
        AssertRejected(OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 1, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.Page(0, serial, 2, 5200, OggOpusTestData.AudioPacket()),
            eos
        ]), 1600);
    }

    [Fact]
    public void Decoded_audio_cache_limits_cover_one_maximum_opus_file()
    {
        var options = new NoteMaterialUploadOptions
        {
            StorageRoot = Path.Combine(Path.GetTempPath(), "pim-audio-options")
        };
        Assert.True(options.IsValid());
        Assert.Equal(checked(NoteAudioFormats.MaxSamplesPerChunk * 2),
            NoteAudioFormats.MaxDecodedOpusFileBytes);

        options.AudioCacheMaxBytes = NoteAudioFormats.MaxDecodedOpusFileBytes - 1;
        Assert.False(options.IsValid());
        options.AudioCacheMaxBytes = NoteAudioFormats.MaxDecodedOpusFileBytes;
        options.MaxConcurrentAudioDecodes = 0;
        Assert.False(options.IsValid());
        options.MaxConcurrentAudioDecodes = 16;
        options.AudioCacheMaxAgeHours = 721;
        Assert.False(options.IsValid());
        options.AudioCacheMaxAgeHours = 24;
        Assert.True(options.IsValid());
    }

    [Fact]
    public void Ogg_validation_rejects_malformed_multipage_tags_tables()
    {
        const uint serial = 0x12345678;
        var head = OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead());
        var audio = OggOpusTestData.Page(0x04, serial, 2, 5112, OggOpusTestData.AudioPacket());

        var extraData = OggOpusTestData.Concat([OggOpusTestData.OpusTags(), [0x00]]);
        AssertRejected(OggOpusTestData.Concat([
            head, OggOpusTestData.Page(0, serial, 1, 0, extraData), audio
        ]), 1600);

        var missingComment = OggOpusTestData.OpusTags("", "first");
        BinaryPrimitives.WriteUInt32LittleEndian(missingComment.AsSpan(12), 2);
        AssertRejected(OggOpusTestData.Concat([
            head, OggOpusTestData.Page(0, serial, 1, 0, missingComment), audio
        ]), 1600);

        var oversizedVendor = OggOpusTestData.OpusTags("v");
        BinaryPrimitives.WriteUInt32LittleEndian(oversizedVendor.AsSpan(8), uint.MaxValue);
        AssertRejected(OggOpusTestData.Concat([
            head, OggOpusTestData.Page(0, serial, 1, 0, oversizedVendor), audio
        ]), 1600);

        var oversizedComment = OggOpusTestData.OpusTags(new string('v', 250), new string('c', 100));
        BinaryPrimitives.WriteUInt32LittleEndian(oversizedComment.AsSpan(16 + 250), uint.MaxValue);
        AssertRejected(OggOpusTestData.Concat([
            head,
            OggOpusTestData.PageWithLacing(0, serial, 1, ulong.MaxValue, [255],
                oversizedComment[..255]),
            OggOpusTestData.PageWithLacing(0x01 | 0x04, serial, 2, 0, [115],
                oversizedComment[255..])
        ]), 1600);

        var emptyPackets = OggOpusTestData.Concat([OggOpusTestData.OpusTags("v"), [0, 0, 0]]);
        AssertRejected(OggOpusTestData.Concat([
            head, OggOpusTestData.Page(0, serial, 1, 0, emptyPackets), audio
        ]), 1600);

        var noMagic = OggOpusTestData.Concat(["OpusTag!"u8.ToArray(), new byte[8]]);
        AssertRejected(OggOpusTestData.Concat([
            head, OggOpusTestData.Page(0, serial, 1, 0, noMagic), audio
        ]), 1600);
    }

    [Fact]
    public void Ogg_validation_rejects_crc_sequence_serial_tags_mapping_empty_and_trailing_pages()
    {
        var crc = OggOpusTestData.Valid(1600);
        crc[^1] ^= 1;
        AssertRejected(crc, 1600);

        const uint serial = 0x12345678;
        AssertRejected(OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 2, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.Page(0x04, serial, 3, 5112, OggOpusTestData.AudioPacket())
        ]), 1600);

        AssertRejected(OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial + 1, 1, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.Page(0x04, serial, 2, 5112, OggOpusTestData.AudioPacket())
        ]), 1600);

        AssertRejected(OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 1, 0, "NotOpusTags"u8.ToArray()),
            OggOpusTestData.Page(0x04, serial, 2, 5112, OggOpusTestData.AudioPacket())
        ]), 1600);

        var truncatedTags = OggOpusTestData.OpusTags();
        BinaryPrimitives.WriteUInt32LittleEndian(truncatedTags.AsSpan(8), uint.MaxValue);
        AssertRejected(OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 1, 0, truncatedTags),
            OggOpusTestData.Page(0x04, serial, 2, 5112, OggOpusTestData.AudioPacket())
        ]), 1600);

        AssertRejected(OggOpusTestData.Valid(1600, family: 2), 1600);

        AssertRejected(OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0x04, serial, 1, 0, OggOpusTestData.OpusTags())
        ]), 1600);

        AssertRejected(OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 1, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.Page(0x04, serial, 2, 5112, OggOpusTestData.AudioPacket()),
            OggOpusTestData.Page(0, serial, 3, 5112, OggOpusTestData.AudioPacket())
        ]), 1600);
    }

    [Fact]
    public void Fifteen_second_chunk_is_one_server_step_without_hardcoding_the_client_chunk_size()
    {
        Assert.Equal(60 * 16_000, NoteAsrPlan.SamplesPerCall);

        var step = Assert.Single(NoteAsrPlan.Build(Version((240_000, "opus"))));
        Assert.Equal(0, step.SourceOffset);
        Assert.Equal(0, step.RecordingOffset);
        Assert.Equal(0, step.TimelineOffset);
        Assert.Equal(240_000, step.Samples);
        Assert.Equal(".opus", Path.GetExtension(step.Path));
    }

    [Fact]
    public void Logical_sixty_second_steps_join_physical_files_on_the_recording_sample_axis()
    {
        var version = Version((240_000, "opus"), (240_000, "opus"), (240_000, "opus"),
            (240_000, "opus"), (240_000, "opus"));

        var steps = NoteAsrPlan.Build(version);

        Assert.Equal(2, steps.Count);
        Assert.Equal(960_000, steps[0].Samples);
        Assert.Equal(4, steps[0].Sources.Count);
        Assert.Collection(steps[0].Sources,
            source => AssertSource(source, 0, 0, 0, 240_000),
            source => AssertSource(source, 1, 240_000, 240_000, 240_000),
            source => AssertSource(source, 2, 480_000, 480_000, 240_000),
            source => AssertSource(source, 3, 720_000, 720_000, 240_000));

        var overlap = NoteAsrPlan.ToSourceSpans(steps[0], 120_000, 480_000);
        Assert.Collection(overlap,
            span => Assert.Equal((120_000L, 0L, 120_000L, 120_000L),
                (span.SourceOffsetSamples, span.StepOffsetSamples,
                    span.RecordingOffsetSamples, span.TimelineOffsetSamples)),
            span => Assert.Equal((0L, 120_000L, 240_000L, 240_000L),
                (span.SourceOffsetSamples, span.StepOffsetSamples,
                    span.RecordingOffsetSamples, span.TimelineOffsetSamples)),
            span => Assert.Equal((0L, 360_000L, 480_000L, 480_000L),
                (span.SourceOffsetSamples, span.StepOffsetSamples,
                    span.RecordingOffsetSamples, span.TimelineOffsetSamples)));

        Assert.Equal(240_000, steps[1].Samples);
        Assert.Equal(4, steps[1].FileIndex);
        Assert.Equal(960_000, steps[1].RecordingOffset);
        Assert.Equal(960_000, steps[1].TimelineOffset);
    }

    [Fact]
    public void Persisted_legacy_tasks_keep_their_original_per_file_plan()
    {
        var version = Version((240_000, "wav"), (240_000, "wav"));
        var legacySteps = NoteAsrPlan.BuildLegacyPerPhysicalFile(version, NoteAsrPlan.SamplesPerCall);
        var state = new NoteAsrState
        {
            Owner = Guid.NewGuid(),
            Request = new(Guid.NewGuid(), Guid.NewGuid(), version.Upload.VersionId, null, "zh"),
            Fingerprint = new string('a', 64),
            NoteId = version.Upload.NoteId,
            InputSha256 = new string('b', 64),
            ManifestSha256 = new string('c', 64),
            Steps = legacySteps,
            SamplesPerCall = NoteAsrPlan.SamplesPerCall
        };

        Assert.Single(NoteAsrPlan.Build(version));
        Assert.Equal(2, NoteAsrPlan.BuildPersistedPlan(version, state).Count);
        Assert.All(NoteAsrPlan.BuildPersistedPlan(version, state), step =>
            Assert.Empty(step.Sources));
    }

    [Fact]
    public void Adaptive_evidence_keeps_historical_wav_receipts_while_new_opus_ranges_fail_closed()
    {
        var step = Assert.Single(NoteAsrPlan.Build(Version(
            (240_000, "opus"), (240_000, "opus"), (240_000, "opus"), (240_000, "opus"))));
        Assert.Null(step.ProviderAudioSha256);
        Assert.Null(NoteAsrProviderAudioReader.FormatForRange(step, 0, step.Samples));
        var rootSpans = NoteAsrPlan.ToSourceSpans(step);
        var decoderVersion = NoteAsrPlan.DecoderVersionFor(rootSpans);
        var childAudits = new List<object>();
        for (var childIndex = 0; childIndex < 2; childIndex++)
        {
            var offset = (long)childIndex * 480_000;
            var samples = 480_000L;
            var requestId = Guid.NewGuid();
            var sourceSpans = NoteAsrPlan.ToSourceSpans(step, offset, samples);
            var providerHash = childIndex == 0 ? new string('b', 64) : new string('c', 64);
            var child = new NoteAsrAttempt
            {
                RequestId = requestId,
                SourceOffsetSamples = sourceSpans[0].SourceOffsetSamples,
                Samples = samples,
                ProviderAudioSha256 = providerHash,
                ProviderAudioFormat = NoteAsrPlan.ProviderAudioFormat,
                DecoderVersion = decoderVersion,
                SourceSpans = sourceSpans.ToList()
            };
            step.Current.Children.Add(child);
            childAudits.Add(new
            {
                requestId,
                offsetSamples = offset,
                samples,
                textSha256 = Digest($"child transcript {childIndex}"),
                providerAudioFormat = child.ProviderAudioFormat,
                providerAudioSha256 = providerHash,
                decoderVersion,
                sourceSpans
            });
        }
        var coverageJson = JsonSerializer.Serialize(new
        {
            recordFormat = "adaptive-transcription-v1",
            sourceAuditVersion = 1,
            sourceSpans = rootSpans,
            providerAudioFormat = NoteAsrPlan.ProviderAudioFormat,
            providerAudioSha256 = (string?)null,
            decoderVersion,
            rootRequestId = step.Current.RequestId,
            executionEpoch = step.ExecutionEpoch,
            children = childAudits
        });
        var result = "adaptive transcript";
        var proof = new NoteAsrSegmentEvidenceEntity
        {
            SegmentIndex = step.Index,
            RecordingId = step.RecordingId,
            RecordingSegment = step.RecordingSegment,
            ChunkIndex = step.ChunkIndex,
            SourceFileIndex = step.FileIndex,
            SourceSha256 = step.Sha256,
            SourceOffsetSamples = step.SourceOffset,
            Samples = step.Samples,
            ReceiptKind = "adaptive",
            ProviderHandle = NoteAsrAcceptedEvidence.AdaptiveProviderHandle(step.Current.RequestId),
            ResultText = result,
            ResultSha256 = Digest(result),
            CoverageJson = coverageJson
        };

        Assert.True(NoteAsrAcceptedEvidence.MatchesStep(proof, step));

        step.Current.Children[0].ProviderAudioFormat = "ogg";
        Assert.False(NoteAsrAcceptedEvidence.MatchesStep(proof, step));
    }

    [Fact]
    public void Adaptive_evidence_accepts_a_single_successful_root_request()
    {
        var step = Assert.Single(NoteAsrPlan.Build(Version((960_000, "opus"))));
        var sourceSpans = NoteAsrPlan.ToSourceSpans(step);
        var providerHash = new string('b', 64);
        var decoderVersion = NoteAsrPlan.OriginalOggProviderAudioDecoderVersion;
        step.Current.Status = "Succeeded";
        step.ProviderAudioFormat = step.Current.ProviderAudioFormat = "ogg";
        step.ProviderAudioSha256 = step.Current.ProviderAudioSha256 = providerHash;
        step.DecoderVersion = step.Current.DecoderVersion = decoderVersion;
        step.Current.SourceSpans = sourceSpans.ToList();
        var text = "adaptive transcript";
        var coverage = JsonSerializer.Serialize(new
        {
            recordFormat = "adaptive-transcription-v1",
            sourceAuditVersion = 1,
            sourceSpans,
            providerAudioFormat = "ogg",
            providerAudioSha256 = (string?)null,
            decoderVersion,
            rootRequestId = step.Current.RequestId,
            executionEpoch = step.ExecutionEpoch,
            children = new[]
            {
                new
                {
                    requestId = step.Current.RequestId,
                    offsetSamples = 0L,
                    samples = step.Samples,
                    textSha256 = Digest(text),
                    providerAudioFormat = step.Current.ProviderAudioFormat,
                    providerAudioSha256 = providerHash,
                    decoderVersion,
                    sourceSpans
                }
            }
        });
        var proof = new NoteAsrSegmentEvidenceEntity
        {
            SegmentIndex = step.Index,
            RecordingId = step.RecordingId,
            RecordingSegment = step.RecordingSegment,
            ChunkIndex = step.ChunkIndex,
            SourceFileIndex = step.FileIndex,
            SourceSha256 = step.Sha256,
            SourceOffsetSamples = step.SourceOffset,
            Samples = step.Samples,
            ReceiptKind = "adaptive",
            ProviderHandle = NoteAsrAcceptedEvidence.AdaptiveProviderHandle(step.Current.RequestId),
            ResultText = text,
            ResultSha256 = Digest(text),
            CoverageJson = coverage
        };

        Assert.True(NoteAsrAcceptedEvidence.MatchesStep(proof, step));
    }

    [Fact]
    public void Evidence_coverage_binds_the_generated_provider_format_to_the_fixed_step()
    {
        var step = Assert.Single(NoteAsrPlan.Build(Version((960_000, "opus"))));
        step.ProviderAudioFormat = "ogg";
        step.ProviderAudioSha256 = new string('b', 64);
        step.DecoderVersion = NoteAsrPlan.OriginalOggProviderAudioDecoderVersion;

        var coverage = NoteAsrSourceAudit.BindEvidenceCoverage("{}", step);

        Assert.True(NoteAsrSourceAudit.MatchesStep(coverage, step));
        Assert.Contains("\"providerAudioFormat\":\"ogg\"", coverage);
        Assert.False(NoteAsrSourceAudit.MatchesStep(
            coverage.Replace("\"providerAudioFormat\":\"ogg\"",
                "\"providerAudioFormat\":\"wav\"", StringComparison.Ordinal), step));
    }

    [Fact]
    public void Source_audit_requirement_distinguishes_legacy_opus_from_schema_v2_opus()
    {
        var legacyStep = Assert.Single(NoteAsrPlan.Build(Version((960_000, "opus"))));
        Assert.False(NoteAsrPlan.RequiresSourceAudit(legacyStep));
        Assert.True(NoteAsrSourceAudit.MatchesStep(null, legacyStep));

        var c12Step = Assert.Single(NoteAsrPlan.Build(VersionWithSchema(2,
            (960_000, "opus"))));
        Assert.True(NoteAsrPlan.RequiresSourceAudit(c12Step));
        Assert.True(NoteAsrPlan.HasCompleteSourceAuditMetadata(c12Step));

        c12Step.Sources[0] = c12Step.Sources[0] with { AudioMetadata = null };
        Assert.True(NoteAsrPlan.RequiresSourceAudit(c12Step));
        Assert.False(NoteAsrPlan.HasCompleteSourceAuditMetadata(c12Step));
        Assert.False(NoteAsrSourceAudit.MatchesStep(null, c12Step));
        Assert.False(NoteAsrSourceAudit.MatchesStep("{}", c12Step));
    }

    [Fact]
    public void Source_audit_rejects_case_variant_duplicate_properties()
    {
        var step = Assert.Single(NoteAsrPlan.Build(Version((960_000, "opus"))));
        var sourceSpans = NoteAsrPlan.ToSourceSpans(step);
        var sourceJson = JsonSerializer.Serialize(sourceSpans,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var path = sourceSpans[0].SourcePath;
        var ambiguousJson = sourceJson.Replace($"\"sourcePath\":\"{path}\",",
            $"\"SourcePath\":\"forged\",\"sourcePath\":\"{path}\",",
            StringComparison.Ordinal);
        using var document = JsonDocument.Parse(ambiguousJson);

        Assert.False(NoteAsrSourceAudit.MatchesSourceSpans(document.RootElement, sourceSpans));
    }

    [Fact]
    public void Sample_slicing_rounds_at_exact_boundaries_and_keeps_chunk_offsets_separate()
    {
        var exact = Assert.Single(NoteAsrPlan.Build(Version((960_000, "wav"))));
        Assert.Equal(960_000, exact.Samples);

        var over = NoteAsrPlan.Build(Version((960_001, "wav")));
        Assert.Equal(2, over.Count);
        Assert.Equal(960_000, over[0].Samples);
        Assert.Equal(0, over[0].SourceOffset);
        Assert.Equal(1, over[1].Samples);
        Assert.Equal(960_000, over[1].SourceOffset);

        var fifteen = NoteAsrPlan.Build(Version((240_000, "opus"), (240_000, "opus")),
            samplesPerCall: 240_000);
        Assert.Equal(2, fifteen.Count);
        Assert.Equal(0, fifteen[0].SourceOffset);
        Assert.Equal(0, fifteen[0].RecordingOffset);
        Assert.Equal(0, fifteen[1].SourceOffset);
        Assert.Equal(240_000, fifteen[1].RecordingOffset);
        Assert.Equal(240_000, fifteen[1].TimelineOffset);
        Assert.All(fifteen, step => Assert.EndsWith(".opus", step.Path));
    }

    [Fact]
    public void One_sample_over_a_fifteen_second_slice_produces_a_visible_remainder()
    {
        var steps = NoteAsrPlan.Build(Version((240_001, "opus")), samplesPerCall: 240_000);
        Assert.Equal(2, steps.Count);
        Assert.Equal(240_000, steps[0].Samples);
        Assert.Equal(1, steps[1].Samples);
        Assert.Equal(240_000, steps[1].SourceOffset);
    }

    private static void Validate(byte[] bytes, long samples)
    {
        NoteOggOpus.Validate(bytes, samples);
    }

    private static void AssertRejected(byte[] bytes, long samples, bool requireTimingMetadata = false)
    {
        var error = Assert.Throws<DomainException>(() =>
            NoteOggOpus.Validate(bytes, samples, requireTimingMetadata));
        Assert.Equal(40001, error.ErrorCode);
    }

    private static void ValidateStreaming(byte[] bytes, int chunkSize, long samples)
    {
        var validator = new NoteOggOpus.Validator();
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
            validator.Write(bytes.AsSpan(offset, Math.Min(chunkSize, bytes.Length - offset)));
        validator.Complete(samples);
    }

    private static void AssertSource(NoteAsrSourceSlice source, int fileIndex, long stepOffset,
        long recordingOffset, long samples)
    {
        Assert.Equal(fileIndex, source.FileIndex);
        Assert.Equal(stepOffset, source.StepOffset);
        Assert.Equal(recordingOffset, source.RecordingOffset);
        Assert.Equal(recordingOffset, source.TimelineOffset);
        Assert.Equal(samples, source.Samples);
    }

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static byte[] TagsStream(byte[] tags, params int[] boundaries)
    {
        const uint serial = 0x12345678;
        var pages = new List<byte[]>
        {
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead())
        };
        var offset = 0;
        uint sequence = 1;
        foreach (var end in boundaries.Append(tags.Length))
        {
            if (end <= offset || end > tags.Length)
                throw new InvalidOperationException("Invalid test tags boundary");
            var chunk = tags[offset..end];
            var last = end == tags.Length;
            if (!last && chunk.Length % 255 != 0)
                throw new InvalidOperationException("Intermediate Ogg packet pages must end at 255 bytes");
            var lacing = last
                ? Lacing(chunk.Length)
                : Enumerable.Repeat((byte)255, chunk.Length / 255).ToArray();
            pages.Add(OggOpusTestData.PageWithLacing(sequence == 1 ? (byte)0 : (byte)0x01,
                serial, sequence, last ? 0 : ulong.MaxValue, lacing, chunk));
            offset = end;
            sequence++;
        }
        pages.Add(OggOpusTestData.Page(0x04, serial, sequence, 5112,
            OggOpusTestData.AudioPacket()));
        return OggOpusTestData.Concat(pages);
    }

    private static byte[] Lacing(int length)
    {
        var lacing = new List<byte>();
        while (length >= 255)
        {
            lacing.Add(255);
            length -= 255;
        }
        lacing.Add((byte)length);
        return lacing.ToArray();
    }

    private static byte[] TinyOpus() => OggOpusTestData.TinyOpus();

    private static JsonElement Chunk(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static NoteMaterialVersionDto Version(params (long Samples, string? Format)[] chunks) =>
        Version(chunks, recordingSchemaVersion: 1);

    private static NoteMaterialVersionDto VersionWithSchema(int recordingSchemaVersion,
        params (long Samples, string? Format)[] chunks) => Version(chunks, recordingSchemaVersion);

    private static NoteMaterialVersionDto Version((long Samples, string? Format)[] chunks,
        int recordingSchemaVersion)
    {
        var recordingId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        long sampleOffset = 0;
        var chunkJson = chunks.Select((chunk, index) =>
        {
            var value = new Dictionary<string, object?>
            {
                ["segment"] = 1, ["index"] = index + 1, ["samples"] = chunk.Samples
            };
            if (chunk.Format is not null)
            {
                value["format"] = chunk.Format;
                value["mimeType"] = chunk.Format == "opus" ? "audio/ogg" : "audio/wav";
            }
            if (recordingSchemaVersion == 2 && chunk.Format == "opus")
            {
                value["codec"] = "opus";
                value["container"] = "ogg";
                value["sampleRateHz"] = NoteAudioFormats.RecordingSampleRateHz;
                value["channels"] = NoteAudioFormats.RecordingChannels;
                value["bitrateBps"] = NoteAudioFormats.RecordingBitrateBps;
                value["encoderVersion"] = "test-libopus-v1";
                value["sampleOffsetSamples"] = sampleOffset;
                value["preSkip48kSamples"] = 312;
                value["granulePosition48kSamples"] = 312 + chunk.Samples * 3;
                value["tailPadding48kSamples"] = 0;
                value["sha256"] = new string('a', 64);
            }
            sampleOffset = checked(sampleOffset + chunk.Samples);
            return value;
        }).ToArray();
        var inputJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            recordings = new[]
            {
                new
                {
                    id = recordingId, noteId, schemaVersion = recordingSchemaVersion, currentSegment = 1,
                    phase = "Completed", chunks = chunkJson
                }
            }
        });
        var files = chunks.Select((chunk, index) => new NoteMaterialUploadFileDto(index,
            NoteAudioFormats.Path(recordingId, 1, index + 1,
                chunk.Format == "opus" ? NoteAudioFormat.Opus : NoteAudioFormat.Wav),
            "AudioChunk", new string('a', 64), 100, 1, [0])).ToArray();
        var upload = new NoteMaterialUploadDto(versionId, noteId, null, null, "Uploaded",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, false, false,
            new(NoteMaterialUploadOptions.PartSizeBytes, NoteMaterialUploadOptions.MaxMetadataCharacters,
                1, 1, 20_000, 10, 2_000, 168), files);
        return new(upload, inputJson, "{}");
    }
}
