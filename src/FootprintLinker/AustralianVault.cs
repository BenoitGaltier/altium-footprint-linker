using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FootprintLinker;

public sealed record VaultFootprint(string Id, string Name, string Comment, string Description, string FolderId,
    string RevisionId, string DataUrl, string ThumbnailUrl, string ImageUrl);
public sealed record FootprintRevisionScheme(string Id, string Name);
public sealed record ReleaseFile(string Id, string Path);

public sealed partial class AltiumClient
{
    internal const string AustralianFootprintDescription = "Imported for Australian team only";
    private const string FootprintFields = """
        id name comment description revisionInternalId folder { folderId }
        dataDownloadUrl imageThumbnailUrl imageFullSizeUrl
        """;

    public async Task<FootprintRevisionScheme> AustralianFootprintScheme(WorkspaceConnection workspace, CancellationToken ct)
    {
        const string query = """
            query AustralianFootprintScheme($workspace: String!) {
              desRevisionNamingSchemeByContentTypeKind(kind: PCB_COMPONENT, workspaceUrl: $workspace) {
                id name
              }
            }
            """;
        var data = await Query(new(workspace.Info.Endpoint), workspace.Token, query, new { workspace = Origin(new(workspace.Info.Endpoint)) }, ct);
        var scheme = Required(data, "desRevisionNamingSchemeByContentTypeKind");
        var id = Text(scheme, "id");
        if (id.Length == 0) throw new AppException("footprintNamingUnavailable");
        return new(id, Text(scheme, "name"));
    }

    private static VaultFootprint ReadVaultFootprint(JsonElement value) => new(Text(value, "id"), Text(value, "name"),
        Text(value, "comment"), Text(value, "description"), value.TryGetProperty("folder", out var folder) ? Text(folder, "folderId") : "",
        Text(value, "revisionInternalId"), Text(value, "dataDownloadUrl"), Text(value, "imageThumbnailUrl"), Text(value, "imageFullSizeUrl"));

    public async Task<VaultFootprint?> GetVaultFootprint(WorkspaceConnection workspace, string id, CancellationToken ct)
    {
        const string query = "query AustralianVaultFootprint($id: ID!) { desFootprintById(id: $id) { " + FootprintFields + " } }";
        var data = await Query(new(workspace.Info.Endpoint), workspace.Token, query, new { id }, ct, allowFootprintNotFound: true);
        if (!data.TryGetProperty("desFootprintById", out var node)) throw new AppException("apiFormat");
        if (node.ValueKind == JsonValueKind.Null) return null;
        var model = ReadVaultFootprint(node);
        if (model.Id != id || string.IsNullOrEmpty(model.RevisionId)) throw new AppException("apiFormat");
        return model;
    }

    public async Task<bool> IsDeletedFootprintRevision(WorkspaceConnection workspace, string revisionId, CancellationToken ct)
    {
        const string query = """
            query AustralianFootprintRevision($workspace: String!, $revisionId: String!) {
              desRevisionDetailsByRevisionId(revisionId: $revisionId, workspaceUrl: $workspace) { revisionId isDeleted }
            }
            """;
        var data = await Query(new(workspace.Info.Endpoint), workspace.Token, query,
            new { workspace = Origin(new(workspace.Info.Endpoint)), revisionId }, ct);
        if (!data.TryGetProperty("desRevisionDetailsByRevisionId", out var revision)) throw new AppException("apiFormat");
        if (revision.ValueKind == JsonValueKind.Null) return true;
        if (!Text(revision, "revisionId").Equals(revisionId, StringComparison.OrdinalIgnoreCase)) throw new AppException("apiFormat");
        return Required(revision, "isDeleted").GetBoolean();
    }

    public async Task<VaultFootprint[]> FindVaultFootprintsByComment(WorkspaceConnection workspace, string value, CancellationToken ct)
    {
        const string query = """
            query AustralianFindFootprints($workspace: String!, $value: String!, $after: String) {
              desLibrary(workspaceUrl: $workspace) {
                footprints(first: 100, after: $after, where: {comment: {eq: $value}}) {
                  nodes {
            """ + FootprintFields + """
                  }
                  pageInfo { hasNextPage endCursor }
                }
              }
            }
            """;
        var endpoint = new Uri(workspace.Info.Endpoint);
        var results = new List<VaultFootprint>();
        var seen = new HashSet<string>();
        string? after = null;
        do
        {
            var data = await Query(endpoint, workspace.Token, query, new { workspace = Origin(endpoint), value, after }, ct);
            var connection = Required(Required(data, "desLibrary"), "footprints");
            results.AddRange(Nodes(connection).Select(ReadVaultFootprint));
            after = NextCursor(connection, seen);
        } while (after is not null);
        return results.ToArray();
    }

    public async Task<string> CreateAustralianFootprint(WorkspaceConnection workspace, string folderId,
        string sourceName, string sourceHash, FootprintRevisionScheme scheme, ReleaseFile[] releasedFiles, CancellationToken ct)
    {
        var data = await Query(new(workspace.Info.Endpoint), workspace.Token, CreateQuery, new
        {
            input = new
            {
                workspaceUrl = Origin(new(workspace.Info.Endpoint)), folderId, name = (string?)null, comment = sourceName,
                description = AustralianFootprintDescription, revisionNamingSchemeId = scheme.Id,
                files = releasedFiles.Select(file => new { fileId = file.Id, relativePath = file.Path }).ToArray(),
                parameters = new[] { new {name = "FootprintLinker_SHA256", value = sourceHash},
                    new {name = "FootprintLinker_SourceName", value = sourceName} }
            }
        }, ct, readOnly: false);
        var payload = Required(data, "desCreateFootprint");
        CheckPayload(payload);
        var id = Text(payload, "footprintId");
        if (id.Length == 0) throw new AppException("apiFormat");
        return id;
    }

    public async Task RemoveDeletedFootprint(WorkspaceConnection workspace, string componentId, string footprintId, CancellationToken ct)
    {
        const string query = """
            mutation AustralianRemoveDeletedFootprint($input: DesRemoveFootprintFromComponentInput!) {
              desRemoveFootprintFromComponent(input: $input) { errors { message } }
            }
            """;
        var data = await Query(new(workspace.Info.Endpoint), workspace.Token, query, new { input = new { componentId, footprintId } }, ct, readOnly: false);
        CheckPayload(Required(data, "desRemoveFootprintFromComponent"));
    }

    public async Task<bool> MatchesReleasedModel(WorkspaceConnection workspace, VaultFootprint model, byte[] source, CancellationToken ct)
    {
        if (model.DataUrl.Length == 0) return false;
        var bytes = await DownloadVaultFile(workspace, model.DataUrl, 256_000_000, ct);
        if (bytes is null) return false;
        using var expected = new MemoryStream(source, writable: false);
        var signature = PcbLibrary.ReleasedContentHash(expected);
        try
        {
            using var storage = new MemoryStream(bytes, writable: false);
            if (IsCompoundFile(bytes)) return PcbLibrary.ReleasedContentHash(storage).AsSpan().SequenceEqual(signature);
            using var zip = new ZipArchive(storage, ZipArchiveMode.Read);
            var entries = zip.Entries.Where(e => Path.GetExtension(e.Name).Equals(".PcbLib", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (entries.Length != 1 || entries[0].Length is < 512 or > 256_000_000) return false;
            using var file = entries[0].Open();
            using var modelBytes = new MemoryStream();
            await file.CopyToAsync(modelBytes, ct);
            if (modelBytes.Length != entries[0].Length) return false;
            modelBytes.Position = 0;
            return PcbLibrary.ReleasedContentHash(modelBytes).AsSpan().SequenceEqual(signature);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or FormatException) { return false; }
    }

    private static bool IsCompoundFile(byte[] bytes) => bytes.AsSpan().StartsWith(
        new byte[] {0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1});

    public async Task<bool> HasVaultPreviews(WorkspaceConnection workspace, VaultFootprint model, CancellationToken ct)
    {
        async Task<bool> Check(string url)
        {
            if (url.Length == 0) return false;
            var bytes = await DownloadVaultFile(workspace, url, 5_000_000, ct);
            return bytes is not null && bytes.AsSpan().StartsWith(new byte[] {137, 80, 78, 71, 13, 10, 26, 10});
        }
        return await Check(model.ThumbnailUrl) && await Check(model.ImageUrl);
    }

    private async Task<byte[]?> DownloadVaultFile(WorkspaceConnection workspace, string address, int maxBytes, CancellationToken ct)
    {
        var origin = new Uri(workspace.Info.Endpoint);
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !(uri.Host.Equals(origin.Host, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".365.altium.com", StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(uri.Host, @"^ccv-[a-z0-9-]+\.s3(?:[.-][a-z0-9-]+)?\.amazonaws\.com$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new AppException("footprintDownloadUnavailable");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (uri.Host == origin.Host && uri.Query.Length == 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workspace.Token);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes)
                throw new AppException("footprintDownloadUnavailable");
            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var output = new MemoryStream();
            var buffer = new byte[64 * 1024];
            for (int length; (length = await stream.ReadAsync(buffer, ct)) > 0;)
            {
                if (output.Length + length > maxBytes) throw new AppException("footprintDownloadUnavailable");
                output.Write(buffer, 0, length);
            }
            return output.ToArray();
        }
        catch (HttpRequestException) { throw new AppException("footprintDownloadUnavailable"); }
        catch (IOException) { throw new AppException("footprintDownloadUnavailable"); }
    }
}
