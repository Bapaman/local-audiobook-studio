using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LocalAudiobookStudio.Application.Voices;
using Microsoft.Extensions.DependencyInjection;

namespace LocalAudiobookStudio.Web.Tests;

public sealed class UploadApiTests
{
    [Theory]
    [InlineData("recording.ogg", VoiceMessageFormat.Ogg)]
    [InlineData("recording.OGA", VoiceMessageFormat.Ogg)]
    [InlineData("recording.opus", VoiceMessageFormat.Ogg)]
    [InlineData("recording.m4a", VoiceMessageFormat.M4a)]
    [InlineData("recording.mp3", VoiceMessageFormat.Mp3)]
    public async Task Configured_decoder_accepts_voice_message_as_the_normal_project_recording(string fileName, VoiceMessageFormat format)
    {
        byte[] wav = ApiTestHost.Wav();
        var decoder = new VoiceMessageDecoder(wav);
        await using var host = await ApiTestHost.StartAsync(configureServices: services => services.AddSingleton<IVoiceRecordingDecoder>(decoder));
        var project = await host.CreateAsync();
        using var bootstrap = await host.SendAsync(HttpMethod.Get, "/api/bootstrap");
        Assert.True((await ApiTestHost.JsonAsync(bootstrap)).GetProperty("capabilities").GetProperty("voiceMessages").GetBoolean());
        var route = $"/api/projects/{project.Id}/voice/recording";
        using var denied = await host.SendAsync(HttpMethod.Post, route,
            ApiTestHost.Multipart([1, 3, 5], $$"""{"fileName":"{{fileName}}","rightsConfirmed":false}"""), project.ETag);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Null(decoder.Source);
        using var upload = await host.SendAsync(HttpMethod.Post, route,
            ApiTestHost.Multipart([1, 3, 5], $$"""{"fileName":"{{fileName}}","rightsConfirmed":true}"""), project.ETag);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        Assert.Equal([1, 3, 5], decoder.Source);
        Assert.Equal(format, decoder.Format);
        var id = (await ApiTestHost.JsonAsync(upload)).GetProperty("voiceRecording").GetProperty("artifactId").GetString();
        using var accepted = await host.SendAsync(HttpMethod.Get, $"/api/projects/{project.Id}/artifacts/{id}");
        Assert.Equal(wav, await accepted.Content.ReadAsByteArrayAsync(ApiTestHost.Token));
        using var duplicate = await host.SendAsync(HttpMethod.Post, route,
            ApiTestHost.Multipart([2, 4], $$"""{"fileName":"{{fileName}}","rightsConfirmed":true}"""), upload.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("voice.recording.exists", (await ApiTestHost.JsonAsync(duplicate)).GetProperty("code").GetString());
        Assert.Equal([1, 3, 5], decoder.Source);
        host.AssertNoParts();
    }

    [Fact]
    public async Task Voice_message_without_decoder_returns_an_explicit_error_without_acceptance()
    {
        await using var host = await ApiTestHost.StartAsync();
        var project = await host.CreateAsync();
        var route = $"/api/projects/{project.Id}/voice/recording";
        using var response = await host.SendAsync(HttpMethod.Post, route,
            ApiTestHost.Multipart([1], """{"fileName":"recording.ogg","rightsConfirmed":true}"""), project.ETag);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("voice.decoder.unavailable", (await ApiTestHost.JsonAsync(response)).GetProperty("code").GetString());
        host.AssertNoParts();
    }

    private sealed class VoiceMessageDecoder(byte[] wav) : IVoiceRecordingDecoder
    {
        public byte[]? Source { get; private set; }
        public VoiceMessageFormat Format { get; private set; }

        public async Task<Stream> DecodeAsync(Stream content, VoiceMessageFormat format, CancellationToken token)
        {
            using var bytes = new MemoryStream();
            await content.CopyToAsync(bytes, token);
            Source = bytes.ToArray();
            Format = format;
            return new MemoryStream(wav);
        }
    }

    [Fact]
    public async Task Accepted_recording_anchor_and_opaque_range_read_work()
    {
        await using var host = await ApiTestHost.StartAsync(); var project = await host.CreateAsync(); byte[] wav = ApiTestHost.Wav();
        using var upload = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/voice/recording", ApiTestHost.Multipart(wav), project.ETag);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        string artifact = (await ApiTestHost.JsonAsync(upload)).GetProperty("voiceRecording").GetProperty("artifactId").GetString()!;
        using var full = await host.SendAsync(HttpMethod.Get, $"/api/projects/{project.Id}/artifacts/{artifact}");
        Assert.Equal(wav, await full.Content.ReadAsByteArrayAsync(ApiTestHost.Token));
        using var rangeRequest = host.Request(HttpMethod.Get, $"/api/projects/{project.Id}/artifacts/{artifact}");
        rangeRequest.Headers.Range = new(44, 59);
        using var range = await host.Client.SendAsync(rangeRequest, ApiTestHost.Token);
        Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
        Assert.Equal($"bytes 44-59/{wav.Length}", range.Content.Headers.ContentRange!.ToString());
        Assert.Equal(wav[44..60], await range.Content.ReadAsByteArrayAsync(ApiTestHost.Token));
        using var anchor = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/voice/anchor", JsonContent.Create(new { startMilliseconds = 0, endMilliseconds = 10000, transcript = "Синтетический текст.", pairListenedAndConfirmed = true }), upload.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, anchor.StatusCode);
        string anchorArtifact = (await ApiTestHost.JsonAsync(anchor)).GetProperty("voiceAnchor").GetProperty("artifactId").GetString()!;
        using var anchorRequest = host.Request(HttpMethod.Get, $"/api/projects/{project.Id}/artifacts/{anchorArtifact}");
        anchorRequest.Headers.Range = new(44, 59);
        using var anchorRange = await host.Client.SendAsync(anchorRequest, ApiTestHost.Token);
        Assert.Equal(HttpStatusCode.PartialContent, anchorRange.StatusCode);
        Assert.Equal(wav[44..60], await anchorRange.Content.ReadAsByteArrayAsync(ApiTestHost.Token));
        using var forged = await host.SendAsync(HttpMethod.Get, $"/api/projects/{project.Id}/artifacts/{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.NotFound, forged.StatusCode);
        using var staging = await host.SendAsync(HttpMethod.Get, $"/api/projects/{project.Id}/artifacts/{artifact}.part");
        Assert.Equal(HttpStatusCode.NotFound, staging.StatusCode);
        host.AssertNoParts();
        await using var reopenedHost = await ApiTestHost.StartAsync(root: host.Root, deleteRootOnDispose: false);
        using var reopened = await reopenedHost.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/open", revision: "\"3\"");
        Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
        Assert.Equal("\"3\"", reopened.Headers.ETag!.Tag);
        Assert.Equal(anchorArtifact, (await ApiTestHost.JsonAsync(reopened)).GetProperty("voiceAnchor").GetProperty("artifactId").GetString());
        using var persisted = await reopenedHost.SendAsync(HttpMethod.Get, $"/api/projects/{project.Id}/artifacts/{artifact}");
        Assert.Equal(wav, await persisted.Content.ReadAsByteArrayAsync(ApiTestHost.Token));
    }

    [Fact]
    public async Task Extra_third_part_is_rejected_before_acceptance_and_cleans_staging()
    {
        await using var host = await ApiTestHost.StartAsync(); var project = await host.CreateAsync();
        using var response = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/voice/recording", ApiTestHost.Multipart(ApiTestHost.Wav(), extra: true), project.ETag);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var get = await host.SendAsync(HttpMethod.Get, $"/api/projects/{project.Id}");
        Assert.Equal(1, (await ApiTestHost.JsonAsync(get)).GetProperty("revision").GetInt64()); host.AssertNoParts();
    }

    [Fact]
    public async Task Chunked_actual_file_limit_rejects_without_mutation()
    {
        await using var host = await ApiTestHost.StartAsync(maximumBytes: 1000); var project = await host.CreateAsync();
        using var response = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/voice/recording", ApiTestHost.Multipart(ApiTestHost.Wav(), chunked: true), project.ETag);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        await AssertUnchangedAsync(host, project.Id);
    }

    [Fact]
    public async Task Chunked_permitted_recording_exceeds_default_kestrel_limit()
    {
        await using var host = await ApiTestHost.StartAsync(); var project = await host.CreateAsync();
        using var response = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/voice/recording", ApiTestHost.Multipart(ApiTestHost.Wav(16_000_000), chunked: true), project.ETag);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); host.AssertNoParts();
    }

    [Fact]
    public async Task Text_file_uses_metadata_and_rejects_extra_part_before_acceptance()
    {
        await using var host = await ApiTestHost.StartAsync(); var project = await host.CreateAsync();
        using var response = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/text/file", ApiTestHost.Multipart(Encoding.UTF8.GetBytes("Привет."), "{\"displayName\":\"Text\"}", extra: true), project.ETag);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var valid = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/text/file", ApiTestHost.Multipart(Encoding.UTF8.GetBytes("Привет."), "{\"displayName\":\"Text\"}"), project.ETag);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
    }

    [Theory]
    [InlineData("utf-8", false)]
    [InlineData("utf-8", true)]
    [InlineData("utf-16LE", true)]
    [InlineData("utf-16BE", true)]
    public async Task Book_file_import_keeps_exact_order_text_and_source_bytes_of_each_chapter(string encodingName, bool withBom)
    {
        await using var host = await ApiTestHost.StartAsync();
        var project = await host.CreateAsync();
        string route = $"/api/projects/{project.Id}";
        string[] titles = ["Вступление", "Глава 1. Фонарь⁄Ночь", "Глава IV — Часы⧵Музей"];
        string[] sources = ["История про Лиду.\r\n\r\n", "  Глава\u00a01. Фонарь/Ночь\rЛида взяла фонарь.\rВ этой главе 2 события.\u2028", "Глава\u202fIV — Часы\\Музей\u2029Засветилось окно ✨."];
        var encoding = Encoding.GetEncoding(encodingName);
        byte[][] bytes = sources.Select(encoding.GetBytes).ToArray();
        if (withBom) bytes[0] = [.. encoding.GetPreamble(), .. bytes[0]];
        using var response = await host.SendAsync(HttpMethod.Post, route + "/text/file",
            ApiTestHost.Multipart(bytes.SelectMany(chunk => chunk).ToArray(), """{"displayName":"Книга.txt","splitChapters":true}"""), project.ETag);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await ApiTestHost.JsonAsync(response);
        var chapters = result.GetProperty("textDocuments").EnumerateArray().ToArray();
        Assert.Equal(3, chapters.Length);
        for (int i = 0; i < chapters.Length; i++)
        {
            var chapter = chapters[i];
            var document = chapter.GetProperty("document");
            Assert.Equal(i, chapter.GetProperty("order").GetInt32());
            Assert.Equal(titles[i], document.GetProperty("displayName").GetString());
            Assert.Equal(sources[i], document.GetProperty("originalText").GetString());
            Assert.Equal("File", document.GetProperty("sourceKind").GetString());
            Assert.Equal(encodingName.ToLowerInvariant(), document.GetProperty("encoding").GetString());
            Assert.Equal(bytes[i].Length, document.GetProperty("byteCount").GetInt64());
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes[i])), document.GetProperty("sha256").GetString());
        }
        var chapterSegments = chapters.SelectMany(chapter => chapter.GetProperty("segmentIds").EnumerateArray()).Select(id => id.GetString());
        Assert.Equal(result.GetProperty("segments").EnumerateArray().Select(segment => segment.GetProperty("id").GetString()), chapterSegments);
        using var reopened = await host.SendAsync(HttpMethod.Get, route);
        Assert.Equal(response.Headers.ETag, reopened.Headers.ETag);
        Assert.Equal(titles, (await ApiTestHost.JsonAsync(reopened)).GetProperty("textDocuments").EnumerateArray()
            .Select(chapter => chapter.GetProperty("document").GetProperty("displayName").GetString()));
    }

    [Theory]
    [InlineData(true, "Глава первая.", "Глава четвёртая — Часы")]
    [InlineData(false, "Глава 1", "Глава IV — Часы")]
    public async Task Book_file_import_spells_only_the_chapter_numbers_when_requested(bool spellNumbers, string firstHeading, string secondHeading)
    {
        await using var host = await ApiTestHost.StartAsync();
        var project = await host.CreateAsync();
        string route = $"/api/projects/{project.Id}";
        string introContinuation = new string('я', 315) + ".";
        string[] sources = [$"Глава 7 {introContinuation}\r\n\r\n", "  Глава\u00a01\r\nЛида взяла 2 книги.\r\n", "Глава IV — Часы\nЧасы пробили 9."];
        string metadata = System.Text.Json.JsonSerializer.Serialize(new
        {
            displayName = "Книга.txt", splitChapters = true, spellChapterNumbers = spellNumbers
        });
        using var import = await host.SendAsync(HttpMethod.Post, route + "/text/file",
            ApiTestHost.Multipart(Encoding.UTF8.GetBytes(string.Concat(sources)), metadata), project.ETag);
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        using var reopened = await host.SendAsync(HttpMethod.Get, route);
        Assert.Equal(import.Headers.ETag, reopened.Headers.ETag);
        var snapshot = await ApiTestHost.JsonAsync(reopened);
        var documents = snapshot.GetProperty("textDocuments").EnumerateArray().Select(chapter => chapter.GetProperty("document")).ToArray();
        Assert.Equal(["Вступление", "Глава 1", "Глава IV — Часы"], documents.Select(document => document.GetProperty("displayName").GetString()));
        Assert.Equal(sources, documents.Select(document => document.GetProperty("originalText").GetString()));
        Assert.Equal(sources.Select(source => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)))),
            documents.Select(document => document.GetProperty("sha256").GetString()));
        var segments = snapshot.GetProperty("segments").EnumerateArray().ToArray();
        Assert.Equal(["Глава 7", introContinuation, "Глава 1", "Лида взяла 2 книги.", "Глава IV — Часы", "Часы пробили 9."],
            segments.Select(segment => segment.GetProperty("normalizedText").GetString()));
        Assert.Equal(["Глава 7", introContinuation, firstHeading, "Лида взяла 2 книги.", secondHeading, "Часы пробили 9."],
            segments.Select(segment => segment.GetProperty("spokenText").GetString()));
        for (int i = 0; i < segments.Length; i++)
        {
            string? expected = spellNumbers ? null : i switch { 2 => "Глава первая.", 4 => "Глава четвёртая — Часы", _ => null };
            if (expected is null) Assert.False(segments[i].TryGetProperty("suggestedSpokenHeading", out _));
            else Assert.Equal(expected, segments[i].GetProperty("suggestedSpokenHeading").GetString());
        }

        var heading = segments[2];
        using var saveAgain = await host.SendAsync(HttpMethod.Patch, route + "/segments/" + heading.GetProperty("id").GetString(),
            JsonContent.Create(new { spokenText = firstHeading }), reopened.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, saveAgain.StatusCode);
        var savedHeading = (await ApiTestHost.JsonAsync(saveAgain)).GetProperty("segments")[2];
        Assert.Equal(heading.GetProperty("contentHash").GetString(), savedHeading.GetProperty("contentHash").GetString());
    }

    [Fact]
    public async Task Reopened_existing_text_suggests_only_the_first_heading_until_it_is_edited()
    {
        await using var host = await ApiTestHost.StartAsync();
        var project = await host.CreateAsync();
        string route = $"/api/projects/{project.Id}";
        const string original = "\r\n  Глава IV — Фонарь\r\nТекст.\r\nГлава 8\r\nЭто цитата.";
        using var import = await host.SendAsync(HttpMethod.Post, route + "/text/paste",
            JsonContent.Create(new { displayName = "Книга", text = original }), project.ETag);
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        using var reopened = await host.SendAsync(HttpMethod.Get, route);
        var snapshot = await ApiTestHost.JsonAsync(reopened);
        var segments = snapshot.GetProperty("segments").EnumerateArray().ToArray();
        Assert.Equal("Глава IV — Фонарь", segments[0].GetProperty("spokenText").GetString());
        Assert.Equal("Глава четвёртая — Фонарь", segments[0].GetProperty("suggestedSpokenHeading").GetString());
        Assert.Equal("Глава 8", segments[2].GetProperty("spokenText").GetString());
        Assert.All(segments.Skip(1), segment => Assert.False(segment.TryGetProperty("suggestedSpokenHeading", out _)));
        Assert.Equal(import.Headers.ETag, reopened.Headers.ETag);

        using var edited = await host.SendAsync(HttpMethod.Patch, route + "/segments/" + segments[0].GetProperty("id").GetString(),
            JsonContent.Create(new { spokenText = "Глава четвёртая. Фонарь." }), reopened.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        var after = await ApiTestHost.JsonAsync(edited);
        Assert.False(after.GetProperty("segments")[0].TryGetProperty("suggestedSpokenHeading", out _));
        Assert.Equal(original, after.GetProperty("textDocument").GetProperty("originalText").GetString());
    }

    [Fact]
    public async Task Heading_near_the_fragment_limit_omits_a_suggestion_that_cannot_be_saved()
    {
        await using var host = await ApiTestHost.StartAsync();
        var project = await host.CreateAsync();
        string original = "Глава 4 — " + new string('я', 310);
        using var import = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/text/paste",
            JsonContent.Create(new { displayName = "Книга", text = original }), project.ETag);
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        var heading = Assert.Single((await ApiTestHost.JsonAsync(import)).GetProperty("segments").EnumerateArray());
        Assert.Equal(original, heading.GetProperty("spokenText").GetString());
        Assert.False(heading.TryGetProperty("suggestedSpokenHeading", out _));
    }

    [Fact]
    public async Task Spelling_chapter_numbers_without_chapter_import_leaves_text_unaccepted()
    {
        await using var host = await ApiTestHost.StartAsync();
        var project = await host.CreateAsync();
        string route = $"/api/projects/{project.Id}";
        using var upload = await host.SendAsync(HttpMethod.Post, route + "/text/file",
            ApiTestHost.Multipart("Глава 1\nТекст."u8.ToArray(), """{"displayName":"Книга.txt","spellChapterNumbers":true}"""), project.ETag);
        Assert.Equal(HttpStatusCode.BadRequest, upload.StatusCode);
        Assert.Equal("request.invalid", (await ApiTestHost.JsonAsync(upload)).GetProperty("code").GetString());
        using var snapshot = await host.SendAsync(HttpMethod.Get, route);
        Assert.Equal(project.ETag, snapshot.Headers.ETag!.Tag);
        Assert.False((await ApiTestHost.JsonAsync(snapshot)).GetProperty("hasAcceptedText").GetBoolean());
    }

    [Theory]
    [InlineData("sparse", 400, "text.chapters.not_found")]
    [InlineData("empty", 400, "text.chapters.empty")]
    [InlineData("limit", 413, "text.project_limit")]
    [InlineData("invalid_word", 400, "text.token_too_long")]
    public async Task Rejected_book_split_leaves_project_empty_and_regular_import_still_works(string example, int status, string code)
    {
        await using var host = await ApiTestHost.StartAsync();
        var project = await host.CreateAsync();
        string route = $"/api/projects/{project.Id}";
        string source = example switch
        {
            "sparse" => "Глава 1\nПервый текст.\nГлава 2 упоминается в середине книги.",
            "empty" => "Глава 1\n\nГлава 2\nПервый текст.",
            "limit" => string.Join("\n", Enumerable.Range(1, 33).Select(i => $"Глава {i}\nТекст главы.")),
            _ => "Глава 1\nПервый текст.\nГлава 2\n" + new string('я', 321)
        };
        using var rejected = await host.SendAsync(HttpMethod.Post, route + "/text/file",
            ApiTestHost.Multipart(Encoding.UTF8.GetBytes(source), """{"displayName":"Книга.txt","splitChapters":true}"""), project.ETag);
        Assert.Equal(status, (int)rejected.StatusCode);
        Assert.Equal(code, (await ApiTestHost.JsonAsync(rejected)).GetProperty("code").GetString());
        using var snapshot = await host.SendAsync(HttpMethod.Get, route);
        Assert.Equal(project.ETag, snapshot.Headers.ETag!.Tag);
        var empty = await ApiTestHost.JsonAsync(snapshot);
        Assert.False(empty.GetProperty("hasAcceptedText").GetBoolean());
        Assert.Empty(empty.GetProperty("segments").EnumerateArray());

        const string regularText = "Глава 1\nПервый текст.\nГлава 2\nПоследний текст.";
        using var accepted = await host.SendAsync(HttpMethod.Post, route + "/text/file",
            ApiTestHost.Multipart(Encoding.UTF8.GetBytes(regularText), """{"displayName":"Книга.txt"}"""), project.ETag);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(regularText, (await ApiTestHost.JsonAsync(accepted)).GetProperty("textDocument").GetProperty("originalText").GetString());
    }

    [Theory]
    [InlineData("order", 400)]
    [InlineData("metadata-file", 400)]
    [InlineData("missing-file", 400)]
    [InlineData("unknown-name", 400)]
    [InlineData("truncated-terminal", 400)]
    [InlineData("metadata-size", 413)]
    [InlineData("header-size", 400)]
    [InlineData("header-count", 400)]
    [InlineData("boundary-size", 400)]
    public async Task Strict_multipart_grammar_and_bounds_reject_without_mutation(string kind, int status)
    {
        await using var host = await ApiTestHost.StartAsync(); var project = await host.CreateAsync();
        string boundary = kind == "boundary-size" ? new string('b', 129) : "synthetic-boundary";
        string metadata = kind == "metadata-size" ? "{\"rightsConfirmed\":true,\"fileName\":\"" + new string('x', 17000) + "\"}" : "{\"rightsConfirmed\":true}";
        string metadataHeaders = "Content-Disposition: form-data; name=\"metadata\"" + (kind == "metadata-file" ? "; filename=\"bad.json\"" : "") + "\r\nContent-Type: application/json\r\n";
        if (kind == "header-size") metadataHeaders += "X-Large: " + new string('x', 17000) + "\r\n";
        if (kind == "header-count") metadataHeaders += string.Concat(Enumerable.Range(0, 17).Select(i => $"X-{i}: v\r\n"));
        byte[] first = Encoding.UTF8.GetBytes($"--{boundary}\r\n{metadataHeaders}\r\n{metadata}\r\n");
        string fileName = kind == "unknown-name" ? "other" : "file";
        byte[] file = [.. Encoding.ASCII.GetBytes($"--{boundary}\r\nContent-Disposition: form-data; name=\"{fileName}\"; filename=\"synthetic.wav\"\r\n\r\n"), .. ApiTestHost.Wav(), .. Encoding.ASCII.GetBytes("\r\n")];
        byte[] terminal = Encoding.ASCII.GetBytes($"--{boundary}--\r\n");
        byte[] body = kind switch
        {
            "order" => [.. file, .. first, .. terminal],
            "missing-file" => [.. first, .. terminal],
            "truncated-terminal" => [.. first, .. file, .. Encoding.ASCII.GetBytes($"--{boundary}-")],
            _ => [.. first, .. file, .. terminal]
        };
        using var content = ApiTestHost.RawMultipart(body, boundary);
        using var response = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/voice/recording", content, project.ETag);
        Assert.Equal(status, (int)response.StatusCode);
        var problem = await ApiTestHost.JsonAsync(response);
        Assert.Equal(status == 413 ? "request.too_large" : "request.multipart.invalid", problem.GetProperty("code").GetString());
        Assert.DoesNotContain("synthetic.wav", problem.ToString());
        Assert.DoesNotContain(host.Root, problem.ToString());
        await AssertUnchangedAsync(host, project.Id);
    }

    [Fact]
    public async Task Advertised_body_over_aggregate_transport_limit_is_rejected_before_reading()
    {
        await using var host = await ApiTestHost.StartAsync(maximumBytes: 1000); var project = await host.CreateAsync();
        using var content = new ByteArrayContent(new byte[1000 + 1024 * 1024 + 1]);
        content.Headers.ContentType = new("multipart/form-data") { Parameters = { new("boundary", "synthetic-boundary") } };
        using var request = host.Request(HttpMethod.Post, $"/api/projects/{project.Id}/voice/recording", content, project.ETag);
        // This rejected unread body exceeds Kestrel's drain cap; do not pool its connection.
        request.Headers.ConnectionClose = true;
        using var response = await host.Client.SendAsync(request, ApiTestHost.Token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("request.too_large", (await ApiTestHost.JsonAsync(response)).GetProperty("code").GetString());
        await AssertUnchangedAsync(host, project.Id);
    }

    [Theory]
    [InlineData(1L << 30)]
    [InlineData(1000)]
    public async Task Chunked_oversized_epilogue_is_rejected_with_large_and_small_file_allowances(long maximumBytes)
    {
        await using var host = await ApiTestHost.StartAsync(maximumBytes); var project = await host.CreateAsync();
        using var form = ApiTestHost.Multipart(maximumBytes == 1000 ? [1] : ApiTestHost.Wav());
        byte[] body = [.. await form.ReadAsByteArrayAsync(ApiTestHost.Token), .. new byte[1024 * 1024 + 1]];
        using var response = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/voice/recording", ApiTestHost.RawMultipart(body), project.ETag);
        // MultipartReader bounds its terminal epilogue before the aggregate cap.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertUnchangedAsync(host, project.Id);
    }

    [Fact]
    public async Task Disconnect_during_file_stream_cleans_staging_before_acceptance()
    {
        await using var host = await ApiTestHost.StartAsync(); var project = await host.CreateAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ApiTestHost.Token);
        using var content = new InterruptedUpload();
        using var request = host.Request(HttpMethod.Post, $"/api/projects/{project.Id}/voice/recording", content, project.ETag);
        var sending = host.Client.SendAsync(request, cancellation.Token);
        await content.PrefixSent.Task.WaitAsync(TimeSpan.FromSeconds(5), ApiTestHost.Token);
        await ApiTestHost.EventuallyAsync(() => Directory.EnumerateFiles(host.Root, "*.part", SearchOption.AllDirectories).Any());
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var response = await sending; });
        await ApiTestHost.EventuallyAsync(() => !Directory.EnumerateFiles(host.Root, "*.part", SearchOption.AllDirectories).Any());
        await AssertUnchangedAsync(host, project.Id);
    }

    [Fact]
    public async Task Playback_leaves_core_ownership_free_and_abort_releases_actual_file_and_ancestry_pins()
    {
        await using var host = await ApiTestHost.StartAsync(); var project = await host.CreateAsync();
        using var upload = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/voice/recording", ApiTestHost.Multipart(ApiTestHost.Wav(16_000_000)), project.ETag);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        string artifact = (await ApiTestHost.JsonAsync(upload)).GetProperty("voiceRecording").GetProperty("artifactId").GetString()!;
        string lockPath = Path.Combine(host.Root, "projects", project.Id, "artifact-ownership.lock");
        string media = Assert.Single(Directory.EnumerateFiles(Path.Combine(host.Root, "projects", project.Id), "*.wav", SearchOption.AllDirectories));
        string parent = Path.GetDirectoryName(media)!;
        using var request = host.Request(HttpMethod.Get, $"/api/projects/{project.Id}/artifacts/{artifact}");
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ApiTestHost.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var lease = File.Open(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.Throws<IOException>(() => { using var writer = File.Open(media, FileMode.Open, FileAccess.Write, FileShare.Read); });
        Assert.False(HasDirectoryRenameAccess(parent));
        Assert.Throws<IOException>(() => Directory.Move(parent, parent + ".moved"));
        response.Dispose();
        await ApiTestHost.EventuallyAsync(() =>
        {
            try { using var writer = File.Open(media, FileMode.Open, FileAccess.Write, FileShare.Read); return HasDirectoryRenameAccess(parent); }
            catch (IOException) { return false; }
        });
        // Both owned media and its effective parent can be renamed after abort.
        Directory.Move(parent, parent + ".moved"); Directory.Move(parent + ".moved", parent);
        using var rangeRequest = host.Request(HttpMethod.Get, $"/api/projects/{project.Id}/artifacts/{artifact}");
        rangeRequest.Headers.Range = new(0, 3);
        using var range = await host.Client.SendAsync(rangeRequest, ApiTestHost.Token);
        Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
        Assert.Equal(Encoding.ASCII.GetBytes("RIFF"), await range.Content.ReadAsByteArrayAsync(ApiTestHost.Token));
    }

    [Theory]
    [InlineData("hardlink", 409, "storage.unavailable")]
    [InlineData("reparse-parent", 404, "project.unavailable")]
    public async Task Accepted_media_aliases_and_reparse_ancestors_are_rejected_preserving_external_sentinel(string kind, int status, string code)
    {
        await using var host = await ApiTestHost.StartAsync(); var project = await host.CreateAsync(); byte[] wav = ApiTestHost.Wav();
        using var upload = await host.SendAsync(HttpMethod.Post, $"/api/projects/{project.Id}/voice/recording", ApiTestHost.Multipart(wav), project.ETag);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        string artifact = (await ApiTestHost.JsonAsync(upload)).GetProperty("voiceRecording").GetProperty("artifactId").GetString()!;
        string media = Assert.Single(Directory.EnumerateFiles(host.Root, "*.wav", SearchOption.AllDirectories));
        string external = Path.Combine(host.Root, "external-synthetic"); Directory.CreateDirectory(external);
        string sentinel = Path.Combine(external, Path.GetFileName(media)); await File.WriteAllBytesAsync(sentinel, wav, ApiTestHost.Token);
        string parent = Path.GetDirectoryName(media)!;
        if (kind == "hardlink") { File.Delete(media); Assert.True(CreateHardLinkW(media, sentinel, 0)); }
        else
        {
            Directory.Move(parent, parent + ".original");
            var start = new ProcessStartInfo("cmd.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("/c"); start.ArgumentList.Add("mklink"); start.ArgumentList.Add("/J"); start.ArgumentList.Add(parent); start.ArgumentList.Add(external);
            using var process = Process.Start(start)!; await process.WaitForExitAsync(ApiTestHost.Token); Assert.Equal(0, process.ExitCode);
        }
        try
        {
            using var response = await host.SendAsync(HttpMethod.Get, $"/api/projects/{project.Id}/artifacts/{artifact}");
            Assert.Equal(status, (int)response.StatusCode);
            var problem = await ApiTestHost.JsonAsync(response);
            Assert.Equal(code, problem.GetProperty("code").GetString());
            Assert.DoesNotContain(host.Root, problem.ToString());
            Assert.Equal(wav, await File.ReadAllBytesAsync(sentinel, ApiTestHost.Token));
        }
        finally { if (kind == "reparse-parent") { Directory.Delete(parent); Directory.Move(parent + ".original", parent); } }
    }

    private static async Task AssertUnchangedAsync(ApiTestHost host, string id)
    {
        using var get = await host.SendAsync(HttpMethod.Get, $"/api/projects/{id}");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var snapshot = await ApiTestHost.JsonAsync(get);
        Assert.Equal(1, snapshot.GetProperty("revision").GetInt64());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, snapshot.GetProperty("voiceRecording").ValueKind);
        host.AssertNoParts();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string filename, string existingFilename, nint security);

    // Results.File may close its content before the wrapper finally disposes
    // ancestry pins. Observe BOTH lifetimes, without moving/deleting in a poll.
    private static bool HasDirectoryRenameAccess(string path)
    {
        using var handle = CreateFileW(path, 0x10000, 7, 0, 3, 0x02200000, 0);
        if (!handle.IsInvalid) return true;
        Assert.Equal(32, Marshal.GetLastWin32Error()); return false;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    private sealed class InterruptedUpload : HttpContent
    {
        public TaskCompletionSource PrefixSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public InterruptedUpload() => Headers.ContentType = new("multipart/form-data") { Parameters = { new("boundary", "synthetic-boundary") } };
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            byte[] prefix = Encoding.ASCII.GetBytes("--synthetic-boundary\r\nContent-Disposition: form-data; name=\"metadata\"\r\nContent-Type: application/json\r\n\r\n{\"rightsConfirmed\":true}\r\n--synthetic-boundary\r\nContent-Disposition: form-data; name=\"file\"; filename=\"synthetic.wav\"\r\n\r\n");
            await stream.WriteAsync(prefix, cancellationToken);
            await stream.WriteAsync(ApiTestHost.Wav().AsMemory(0, 500000), cancellationToken);
            await stream.FlushAsync(cancellationToken); PrefixSent.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }
}
