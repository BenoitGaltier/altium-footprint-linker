using System.Net;
using System.Text.Json;
using System.IO.Compression;

namespace FootprintLinker.Tests;

internal sealed partial class FakeAltium
{
    private sealed record Model(string Id, string Name, string Comment, string Description, string FolderId,
        Dictionary<string, byte[]> Files, bool Deleted = false);
    private readonly Dictionary<string, Model> models = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> uploads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Parameter[]> revisionParameters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Parameter[]> itemParameters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> activeNodes = new(StringComparer.Ordinal);
    public bool BlankItemAusId, BlankRevisionAusId, OmitPublishedPreviews;
    public bool ReleaseDataUnavailable, ZipReleaseData;
    public int RevisionWrites, RemovedLinks;
    public List<string> PublishedNames { get; } = [];

    private string CurrentNode(string id) => activeNodes.GetValueOrDefault(id, id);
    private static string ItemKey(string nodeId) => nodeId.Replace("-new", "", StringComparison.Ordinal);

    private IEnumerable<Parameter> RevisionParameters(string id)
    {
        if (revisionParameters.TryGetValue(id, out var saved)) return saved;
        var defaults = new List<Parameter> { new(ParameterField, "00042", "TEXT") };
        if (AustralianScenario && ItemKey(id) == "c1")
        {
            defaults.Add(new("Value", ChangedAustralianValue ? "Changed value" : "Switch IC", "TEXT"));
            defaults.Add(new("Resistance","220 Ω","RESISTANCE","2.20E+2"));
            if (BlankRevisionAusId) defaults.Add(new("AUS_ID", "", "TEXT"));
        }
        return defaults;
    }

    private IEnumerable<Parameter> ItemParameters(string id)
    {
        if (itemParameters.TryGetValue(ItemKey(id), out var saved)) return saved;
        var defaults = new List<Parameter>();
        if (AustralianIds.TryGetValue(ItemKey(id), out var value)) defaults.Add(new("AUS_ID", value, "TEXT"));
        else if (AustralianScenario && BlankItemAusId && ItemKey(id) == "c1") defaults.Add(new("AUS_ID", "", "TEXT"));
        if (AustralianScenario && BlankItemAusId && ItemKey(id) == "c1") defaults.Add(new("Keep", "item marker", "TEXT"));
        return defaults;
    }

    private static object ApiParameter(Parameter p) => new {name=p.Name,value=p.Value,type=p.Type,realValue=p.RealValue};

    private object FootprintData(Model model)
    {
        var path = "https://fixture.altium.com/vault/" + model.Id;
        return new {id=model.Id,name=model.Name,comment=model.Comment,description=model.Description,
            revisionInternalId=model.Id,folder=new {folderId=model.FolderId,path=FootprintFolders.Single(f=>f.Id==model.FolderId).Path},
            dataDownloadUrl=path+"/model",imageThumbnailUrl=OmitPublishedPreviews ? "" : path+"/small",imageFullSizeUrl=OmitPublishedPreviews ? "" : path+"/full"};
    }

    public void AddDeletedAssociation(string componentId, string name, string footprintId)
    {
        var model = new Model(footprintId, name+"-1", name, "Imported by Footprint Linker", "fp-folder", [], Deleted:true);
        models.Add(footprintId, model);
        Links[componentId].Add(FootprintData(model));
    }

    public void AddExistingAustralianAssociation(string componentId, string footprintId) =>
        Links[componentId].Add(FootprintData(models[footprintId]));

    private object MutateAustralianId(JsonElement input, bool revision)
    {
        var id = input.GetProperty("componentId").GetString()!;
        var before = (revision ? RevisionParameters(id) : ItemParameters(id)).ToArray();
        var parameters = input.GetProperty("parameters").Deserialize<Parameter[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var target = parameters.Single(AustralianPlanner.IsAusId);
        if (input.GetProperty("replaceExisting").GetBoolean() != before.Any(AustralianPlanner.IsAusId) ||
            !parameters.Where(p => !AustralianPlanner.IsAusId(p)).SequenceEqual(before.Where(p => !AustralianPlanner.IsAusId(p))))
            throw new Exception("Unrelated typed parameters were not preserved");
        ParameterWrites++;
        if (revision)
        {
            RevisionWrites++;
            var newId = id + "-new";
            activeNodes[ItemKey(id)] = newId;
            revisionParameters[newId] = parameters;
            Links[newId] = Links[id].ToList();
            return new { desUpdateComponentRevisionParameters=new { componentId=newId, errors=Array.Empty<object>() } };
        }
        AustralianIds[ItemKey(id)] = target.Value;
        itemParameters[ItemKey(id)] = parameters;
        return new { desUpdateComponentItemParameters=new {componentId=id,errors=Array.Empty<object>()} };
    }

    private async Task<HttpResponseMessage> CaptureUpload(MultipartFormDataContent payload, CancellationToken ct)
    {
        var id = "uploaded-" + Uploads;
        var part = payload.Single();
        if (part.Headers.ContentDisposition?.FileName?.Trim('"').EndsWith(".png", StringComparison.OrdinalIgnoreCase) == true &&
            part.Headers.ContentType?.MediaType != "image/png") throw new Exception("Preview must use the PNG media type");
        uploads[id] = await part.ReadAsByteArrayAsync(ct);
        return Json(id);
    }

    private void CaptureAustralianRelease(JsonElement input, string id, string folder)
    {
        if (input.GetProperty("revisionNamingSchemeId").GetString() != "fixture-scheme" ||
            input.GetProperty("description").GetString() != "Imported for Australian team only")
            throw new Exception("Missing workspace revision naming scheme or Australian description");
        if (input.GetProperty("name").ValueKind != JsonValueKind.Null)
            throw new Exception("The server must allocate the Item ID using the folder naming scheme");
        var name = "PCC-003-" + (Creates + 61).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
        var comment = input.GetProperty("comment").GetString()!;
        var files = input.GetProperty("files").EnumerateArray().ToDictionary(f => f.GetProperty("relativePath").GetString()!,
            f => uploads[f.GetProperty("fileId").GetString()!], StringComparer.Ordinal);
        if (files.Count != 3 || !files.ContainsKey("Released/"+comment+".PcbLib") || !files.ContainsKey("Preview/2D-S.png") ||
            !files.ContainsKey("Preview/2D-F.png")) throw new Exception("Incorrect release files");
        PublishedNames.Add(name);
        models.Add(id, new(id, name+"-1", comment, "Imported for Australian team only", folder, files));
    }

    private HttpResponseMessage VaultDownload(string path)
    {
        var tokens = path.Split('/');
        var model = models[tokens[2]];
        if (tokens[3] == "model" && ReleaseDataUnavailable)
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        var bytes = tokens[3] switch
        {
            "model" => model.Files.Single(f => f.Key.StartsWith("Released/", StringComparison.Ordinal)).Value,
            "small" => model.Files["Preview/2D-S.png"],
            _ => model.Files["Preview/2D-F.png"]
        };
        if (tokens[3] == "model" && ZipReleaseData)
        {
            using var output = new MemoryStream();
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = zip.CreateEntry(model.Comment + ".PcbLib").Open())
                entry.Write(bytes);
            bytes = output.ToArray();
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    }

    private object? AustralianOperation(string query, JsonElement vars)
    {
        if (query.Contains("AustralianFootprintScheme"))
            return new { desRevisionNamingSchemeByContentTypeKind = new {id="fixture-scheme",name="Workspace scheme",itemRevisionSeparator="-",levels=new[]{new{name="Revision"}}} };
        if (query.Contains("AustralianFindFootprints"))
        {
            var value = vars.GetProperty("value").GetString()!;
            var existing = models.Values.Where(m => m.Comment == value).Select(FootprintData).ToList();
            return new { desLibrary=new { footprints=Page(existing.ToArray()) } };
        }
        if (query.Contains("AustralianVaultFootprint"))
        {
            var id = vars.GetProperty("id").GetString()!;
            return new { desFootprintById=models.TryGetValue(id,out var model)?FootprintData(model):null };
        }
        if (query.Contains("AustralianFootprintRevision"))
        {
            var revisionId = vars.GetProperty("revisionId").GetString()!;
            return new { desRevisionDetailsByRevisionId=new {revisionId,isDeleted=models[revisionId].Deleted} };
        }
        if (query.Contains("AustralianRemoveDeletedFootprint"))
        {
            var input = vars.GetProperty("input");
            var id = input.GetProperty("footprintId").GetString()!;
            if (!models[id].Deleted) throw new Exception("Tried to remove a live model");
            var componentId = input.GetProperty("componentId").GetString()!;
            Links[componentId].RemoveAll(link => JsonSerializer.SerializeToElement(link).GetProperty("id").GetString() == id);
            RemovedLinks++;
            return new { desRemoveFootprintFromComponent=new { errors=Array.Empty<object>() } };
        }
        return null;
    }
}
