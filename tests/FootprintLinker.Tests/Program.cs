using FootprintLinker;
using FootprintLinker.Tests;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var passed=0;var failed=0;
void Check(bool value,string why="Assertion failed"){if(!value)throw new Exception(why);}
async Task Test(string name,Func<Task> action){try{await action();Console.WriteLine("PASS "+name);passed++;}catch(Exception ex){Console.WriteLine("FAIL "+name+": "+ex);failed++;}}
Task Sync(Action action){action();return Task.CompletedTask;}
const string csv="Item;Description;Supplier;Supplier Name;Supplier Item No;footprint\r\n00042;Test;S;Supplier;R;SOT-23\r\n";
var root=Path.Combine(Path.GetTempPath(),"FootprintLinker-tests-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
try
{
await Test("CSV delimiters, leading zeros, reordered headers and BOM",()=>Sync(()=>{
 foreach(var separator in new[]{';',',','|','\t'})Check(CsvImport.Parse("\uFEFF"+csv.Replace(';',separator))[0].Item=="00042");
 Check(CsvImport.Parse("footprint,Item,Description,Supplier,Supplier Name,Supplier Item No\nSOT-23,00042,x,s,n,r")[0].Footprint=="SOT-23");
}));
await Test("Quoted multiline CSV and escaped quotes",()=>Sync(()=>Check(CsvImport.Parse(csv.Replace(";Test;",";\"Line 1\nLine \"\"2\"\"\";"))[0].Description=="Line 1\nLine \"2\"")));
await Test("Malformed CSV fails closed",()=>Sync(()=>{
 foreach(var value in new[]{"Item;footprint\nx;y",csv.Replace(";Test;",";\"unfinished;"),csv.Replace(";Test;",";Too;Many;")}){
 bool rejected=false;try{CsvImport.Parse(value);}catch(AppException){rejected=true;}Check(rejected);}
}));
await Test("AU_ID inheritance, exact values, conflicting values",()=>Sync(()=>{
 Check(Planner.MatchValue([new("AU_ID","00042")],[new("AU_ID","42")])=="00042");
 Check(Planner.MatchValue([],[new("au_id"," 00042 ")])=="00042");Check(Planner.MatchValue([new("AU_ID","" )],[new("AU_ID","00042")]) is null);
 Check(Planner.MatchValue([new("AU_ID","00042"),new("AU_ID","42")],[]) is null);
}));
await Test("URL restrictions block credential exfiltration",()=>Sync(()=>{
 Check(AltiumClient.Endpoint("example.365.altium.com").AbsoluteUri=="https://example.365.altium.com/api/graphql");
 foreach(var url in new[]{"https://evil.example","https://example.altium.com.evil.example","http://example.altium.com","https://x@foo.altium.com","https://foo.altium.com/?token=x","https://foo.altium.com:8443"}){
 bool rejected=false;try{AltiumClient.Endpoint(url);}catch(AppException){rejected=true;}Check(rejected,url);}
}));
var library=Path.Combine(root,"source.PcbLib");PcbFixture.Write(library,"SOT-23","SOIC-8");
await Test("Native PcbLib multi-footprint names and extraction",()=>Sync(()=>{
 Check(PcbLibrary.Names(library).SequenceEqual(new[]{"SOT-23","SOIC-8"}));
 var extracted=PcbLibrary.Extract(library,"SOT-23");var path=Path.Combine(root,"extracted.PcbLib");File.WriteAllBytes(path,extracted);
 Check(PcbLibrary.Names(path).SequenceEqual(new[]{"SOT-23"}));
 var text=Encoding.ASCII.GetString(extracted);Check(text.Contains("OPAQUE_GEOMETRY_SOT-23"));Check(!text.Contains("OPAQUE_GEOMETRY_SOIC-8"));
 Check(PcbLibrary.Names(library).Length==2,"Source file was modified");File.Delete(path);
}));
await Test("Duplicate CSV pairs and ambiguous files are blocked",()=>Sync(()=>{
 var component=new Component("c1","C1","1","",null,"",[new("AU_ID","00042")],[],[]);
 var file=new LibraryFile(library,"source.PcbLib","hash",["SOT-23"]);
 var rows=Planner.Build(CsvImport.Parse(csv+"00042;Test;S;Supplier;R;SOT-23\n"),[component],new([file],[]));Check(rows[0].Status=="ready"&&rows[1].Reason=="duplicateCsvRow");
 Check(Planner.Build(CsvImport.Parse(csv+"00042;Test;S;Supplier;R;SOT-23.PcbLib\n"),[component],new([file],[]))[1].Reason=="duplicateCsvRow");
 Check(Planner.Build(CsvImport.Parse(csv),[component],new([file,file with{Path="other"}],[]))[0].Reason=="ambiguousFile");
}));
await Test("Source managed GUID bindings are neutralized without moving binary offsets",()=>Sync(()=>{
 var bytes=Encoding.Latin1.GetBytes("opaque\0|ITEMGUID=12345678-1234-1234-1234-123456789012|REVISIONGUID={87654321-1234-1234-1234-123456789012}|END=unchanged\0");
 var clean=PcbLibrary.RemoveManagedBindings(bytes);Check(clean.Length==bytes.Length);var text=Encoding.Latin1.GetString(clean);
 Check(!text.Contains("12345678-1234")&&!text.Contains("87654321-1234"));Check(text.IndexOf("|END",StringComparison.Ordinal)==Encoding.Latin1.GetString(bytes).IndexOf("|END",StringComparison.Ordinal));
}));
await Test("DPAPI state is encrypted, atomic, locked and restorable",()=>Sync(()=>{
 var dir=Path.Combine(root,"dpapi");var state=new StoredState(1,new(new("workspace","Test","https://fixture.altium.com/api/graphql",0,[]),"fixture-token"),null,null,[]);
 using(var store=new LocalStore(dir)){store.Save(state);store.Save(state);Check(store.Load()!.Connection!.Token=="fixture-token");Check(!Encoding.UTF8.GetString(File.ReadAllBytes(store.FilePath)).Contains("fixture-token"));
 bool locked=false;try{using var second=new LocalStore(dir);}catch(AppException ex){locked=ex.Code=="storageInUse";}Check(locked);}
 using(var store=new LocalStore(dir)){Check(store.Load()!.Connection!.Info.Name=="Test");store.Clear();Check(!File.Exists(store.FilePath)&&!File.Exists(store.FilePath+".bak"));}
}));

async Task<(HttpClient Client,Microsoft.AspNetCore.Builder.WebApplication App,FakeAltium Fake)> Host(string name,FakeAltium? fake=null,FakeDirectoryPicker? picker=null)
{
 fake??=new();var handler=fake;
 var app=AppHost.Build(["--port","0","--data-dir",Path.Combine(root,name)],s=>{s.AddSingleton(new HttpClient(handler){Timeout=TimeSpan.FromSeconds(10)});if(picker is not null)s.AddSingleton<IDirectoryPicker>(picker);});
 await app.StartAsync();var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
 var client=new HttpClient{BaseAddress=new(address)};client.DefaultRequestHeaders.Add("X-Linker-Session",AppHost.SessionKey(app));return(client,app,fake);
}
async Task<JsonElement> Post(HttpClient client,string path,object body)
{using var response=await client.PostAsJsonAsync(path,body);var text=await response.Content.ReadAsStringAsync();Check(response.IsSuccessStatusCode,path+" "+text);return JsonDocument.Parse(text.Length==0?"{}":text).RootElement.Clone();}
async Task<JsonElement> Poll(HttpClient client,string id)
{for(int i=0;i<1400;i++){var result=await client.GetFromJsonAsync<JsonElement>("/api/jobs/"+id);if(result.GetProperty("status").GetString()!="running")return result;await Task.Delay(30);}throw new Exception("Job timeout");}
async Task<JsonElement> Analyze(HttpClient client,string matchField="AU_ID"){var job=await Post(client,"/api/analyze",new{csv,directory=root,matchField});var result=await Poll(client,job.GetProperty("id").GetString()!);Check(result.GetProperty("status").GetString()=="completed",result.ToString());return result.GetProperty("result").Clone();}
async Task<JsonElement> Apply(HttpClient client,JsonElement plan){var job=await Post(client,"/api/apply",new{planId=plan.GetProperty("id").GetString(),rowIds=plan.GetProperty("rows").EnumerateArray().Where(r=>r.GetProperty("status").GetString()=="ready").Select(r=>r.GetProperty("id").GetString()).ToArray()});return await Poll(client,job.GetProperty("id").GetString()!);}
await Test("HTTP session security, one upload shared by two AU_ID matches, append verification",async()=>{
 var (client,app,fake)=await Host("http");await using(app){using(client){
 using var anonymous=new HttpClient{BaseAddress=client.BaseAddress};Check((await anonymous.GetAsync("/api/session")).StatusCode==HttpStatusCode.Forbidden);
 using var origin=new HttpRequestMessage(HttpMethod.Get,"/api/session");origin.Headers.Add("Origin","https://evil.example");Check((await client.SendAsync(origin)).StatusCode==HttpStatusCode.Forbidden);
 await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="Bearer fixture-token"});
 var state=await client.GetStringAsync("/api/session");Check(!state.Contains("fixture-token"));
 var plan=await Analyze(client);Check(plan.GetProperty("rows").GetArrayLength()==2);
 var applied=await Apply(client,plan);Check(applied.GetProperty("result").GetProperty("results").EnumerateArray().All(r=>r.GetProperty("status").GetString()=="imported"),applied.ToString());
 Check(applied.GetProperty("result").GetProperty("plan").GetProperty("rows")[0].GetProperty("csv").GetProperty("item").GetString()=="00042","Import report lost CSV provenance");
 Check(fake.Creates==1&&fake.Uploads==1&&fake.Adds==2,$"creates={fake.Creates} uploads={fake.Uploads} adds={fake.Adds}");
 var repeated=await Analyze(client);Check(repeated.GetProperty("rows").EnumerateArray().All(r=>r.GetProperty("status").GetString()=="alreadyLinked"));
 await app.StopAsync();}}
});
await Test("Uncertain create is not retried, including after application restart",async()=>{
 var fake=new FakeAltium{FailCreation=true};var (client,app,_)=await Host("uncertain",fake);
 await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});var plan=await Analyze(client);var result=await Apply(client,plan);Check(fake.Creates==1&&fake.Adds==0,result.ToString());await app.StopAsync();}}
 var (next,restarted,_2)=await Host("uncertain",fake);
 await using(restarted){using(next){Check(fake.Calls>0);var before=fake.Calls;var state=await next.GetStringAsync("/api/session");Check(fake.Calls==before,"Restore contacted Altium");Check(!state.Contains("fixture-token"));
 await Post(next,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token=""});var plan=await Analyze(next);await Apply(next,plan);Check(fake.Creates==1,"Uncertain creation retried");await restarted.StopAsync();}}
});
await Test("Uncertain append is reconciled by reading the remote association",async()=>{
 var (client,app,fake)=await Host("append",new(){FailAssociation=true});await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});await Apply(client,await Analyze(client));Check(fake.Adds==2);var repeated=await Analyze(client);Check(repeated.GetProperty("rows").EnumerateArray().All(r=>r.GetProperty("status").GetString()=="alreadyLinked"));Check(fake.Creates==1);await app.StopAsync();}}
});
await Test("Partial inventory blocks all remote writes",async()=>{
 var(client,app,fake)=await Host("partial",new(){PartialInventory=true});await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});var plan=await Analyze(client);Check(plan.GetProperty("warnings").GetArrayLength()>0);var response=await client.PostAsJsonAsync("/api/apply",new{planId=plan.GetProperty("id").GetString(),rowIds=plan.GetProperty("rows").EnumerateArray().Select(r=>r.GetProperty("id").GetString()).ToArray()});Check(response.StatusCode==HttpStatusCode.Conflict);Check(fake.Creates==0&&fake.Adds==0);await app.StopAsync();}}
});
await Test("Inherited folder naming scheme is used for footprint creation",async()=>{
 var(client,app,fake)=await Host("naming",new(){UseNamingScheme=true});await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});var result=await Apply(client,await Analyze(client));Check(result.GetProperty("result").GetProperty("results").EnumerateArray().All(r=>r.GetProperty("status").GetString()=="imported"),result.ToString());Check(fake.Creates==1);await app.StopAsync();}}
});
await Test("Missing AU_ID produces explicit unmatched CSV rows",async()=>{
 var(client,app,fake)=await Host("missing",new(){MissingParameter=true});await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});var result=await Analyze(client);Check(result.GetProperty("rows")[0].GetProperty("reason").GetString()=="componentNotFound");Check(fake.Creates==0);await app.StopAsync();}}
});
await Test("File changes between analysis and import block uploads",async()=>{
 var(client,app,fake)=await Host("changed");await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});var result=await Analyze(client);var bytes=File.ReadAllBytes(library);try{File.AppendAllText(library,"changed");var applied=await Apply(client,result);Check(applied.GetProperty("result").GetProperty("results").EnumerateArray().All(r=>r.GetProperty("error").GetString()=="fileChanged"),applied.ToString());Check(fake.Uploads==0);}finally{File.WriteAllBytes(library,bytes);}await app.StopAsync();}}
});
await Test("Manual recovery reuses a verified footprint ID after an uncertain creation",async()=>{
 var(client,app,fake)=await Host("recovery",new(){FailCreation=true});await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});await Apply(client,await Analyze(client));
 var state=await client.GetFromJsonAsync<JsonElement>("/api/session");var key=state.GetProperty("journal")[0].GetProperty("key").GetString();
 await Post(client,"/api/recover",new{key,footprintId="new-footprint"});fake.FailCreation=false;
 var result=await Apply(client,await Analyze(client));Check(result.GetProperty("result").GetProperty("results").EnumerateArray().All(r=>r.GetProperty("status").GetString()=="imported"),result.ToString());Check(fake.Creates==1&&fake.Adds==2);await app.StopAsync();}}
});
await Test("Configured matching field controls analysis, apply and persisted preferences",async()=>{
 var fake=new FakeAltium{ParameterField="ERP_ID"};var(client,app,_)=await Host("field",fake);await using(app){using(client){
 await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});
 Check((await Analyze(client)).GetProperty("rows")[0].GetProperty("reason").GetString()=="componentNotFound");
 await Post(client,"/api/preferences",new{matchField=" ERP_ID "});var plan=await Analyze(client,"ERP_ID");
 Check(plan.GetProperty("matchField").GetString()=="ERP_ID"&&plan.GetProperty("rows").GetArrayLength()==2);
 Check((await Apply(client,plan)).GetProperty("result").GetProperty("results").EnumerateArray().All(r=>r.GetProperty("status").GetString()=="imported"));
 await app.StopAsync();}}
 var(next,restarted,_2)=await Host("field",fake);await using(restarted){using(next){var state=await next.GetFromJsonAsync<JsonElement>("/api/session");Check(state.GetProperty("matchField").GetString()=="ERP_ID");Check(!state.GetProperty("connected").GetBoolean());await restarted.StopAsync();}}
});
await Test("One selected component is modified and analysis performs no writes",async()=>{
 var(client,app,fake)=await Host("selection");await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});var plan=await Analyze(client);
 Check(fake.Uploads==0&&fake.Creates==0&&fake.Adds==0);
 var row=plan.GetProperty("rows")[0];var target=row.GetProperty("componentId").GetString()!;
 var job=await Post(client,"/api/apply",new{planId=plan.GetProperty("id").GetString(),rowIds=new[]{row.GetProperty("id").GetString()}});var result=await Poll(client,job.GetProperty("id").GetString()!);
 Check(result.GetProperty("result").GetProperty("results").GetArrayLength()==1);Check(fake.Adds==1&&fake.Links[target].Count==2&&fake.Links[target=="c1"?"c2":"c1"].Count==1);await app.StopAsync();}}
});
await Test("Destinations are inferred separately from each default footprint",async()=>{
 var fake=new FakeAltium{FootprintFolders=[new("fp-folder","Models/Footprints/Resistors"),new("fp-other","Models/Footprints/Transistors")]};
 fake.Links["c2"][0]=new{id="default-other",name="DEFAULT-OTHER",folder=new{folderId="fp-other",path="Models/Footprints/Transistors"}};
 var(client,app,_)=await Host("destinations",fake);await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});var plan=await Analyze(client);
 Check(plan.GetProperty("rows").EnumerateArray().Select(r=>r.GetProperty("destination").GetProperty("id").GetString()).Distinct().Count()==2);
 var result=await Apply(client,plan);Check(result.GetProperty("result").GetProperty("results").EnumerateArray().All(r=>r.GetProperty("status").GetString()=="imported"),result.ToString());
 Check(fake.Creates==2&&fake.CreatedFolders.ToHashSet().SetEquals(new[]{"fp-folder","fp-other"}));await app.StopAsync();}}
});
await Test("Destination changes before apply block upload",async()=>{
 var fake=new FakeAltium{FootprintFolders=[new("fp-folder","Models/Footprints/Resistors"),new("fp-other","Models/Footprints/Transistors")]};
 var(client,app,_)=await Host("destination-change",fake);await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});var plan=await Analyze(client);
 foreach(var id in new[]{"c1","c2"})fake.Links[id][0]=new{id="moved",name="DEFAULT",folder=new{folderId="fp-other",path="Models/Footprints/Transistors"}};
 var result=await Apply(client,plan);Check(result.GetProperty("result").GetProperty("results").EnumerateArray().All(r=>r.GetProperty("error").GetString()=="destinationChanged"));Check(fake.Uploads==0&&fake.Creates==0&&fake.Adds==0);await app.StopAsync();}}
});
await Test("Destination inference prioritizes default, uses common folder and homologous component path",()=>Sync(()=>{
 LibraryFolder[] folders=[new("res","Components/Models/Footprints/Passives/Resistors"),new("cap","Components/Models/Footprints/Passives/Capacitors")];
 var c=new ComponentDetails("c","C","1",[],[],[new("a","A","res"),new("b","B","cap")],"Components/Passives/Capacitors");
 Check(Planner.Destination(c,folders).Folder!.Id=="res");
 Check(Planner.Destination(c with{Footprints=[new("a","A"),new("b","B","cap")]},folders).Source=="existingFootprints");
 Check(Planner.Destination(c with{Footprints=[]},folders).Folder!.Id=="cap");
 Check(Planner.Destination(c with{Footprints=[new("a","A"),new("b","B","res"),new("c","C","cap")]},folders).Source=="destinationAmbiguous");
 Check(Planner.Destination(c with{Footprints=[],FolderPath="Components/Unknown"},folders).Source=="destinationNotFound");
 Check(Planner.Destination(c with{Footprints=[]},folders.Append(new("cap2","Other/Passives/Capacitors")).ToArray()).Source=="destinationAmbiguous");
}));
await Test("Recursive local search preserves relative paths and does not use them to break name ties",()=>Sync(()=>{
 var tree=Path.Combine(root,"recursive");var nested=Path.Combine(tree,"Passives","Resistors");Directory.CreateDirectory(nested);
 PcbFixture.Write(Path.Combine(nested,"different-filename.PcbLib"),"NESTED_ONLY");var catalog=PcbLibrary.Catalog(tree,CancellationToken.None);
 Check(catalog.Files.Length==1&&catalog.Files[0].RelativePath==Path.Combine("Passives","Resistors","different-filename.PcbLib"));
 var row=new CsvRow(2,"00042","","","","","NESTED_ONLY");Check(Planner.FindFile(row,catalog).File is not null);
 var other=Path.Combine(tree,"Other");Directory.CreateDirectory(other);PcbFixture.Write(Path.Combine(other,"duplicate.PcbLib"),"NESTED_ONLY");
 Check(Planner.FindFile(row,PcbLibrary.Catalog(tree,CancellationToken.None)).Error=="ambiguousFile");Directory.Delete(tree,true);
}));
await Test("Matched components remain visible when the local footprint is missing",()=>Sync(()=>{
 var c=new Component("c","C","1","",null,"",[new("AU_ID","00042")],[],[]);
 var row=Planner.Build(CsvImport.Parse(csv),[c],new([],[]))[0];Check(row.ComponentId=="c"&&row.Status=="blocked"&&row.Reason=="fileNotFound");
}));
await Test("Folder picker endpoint returns selection and preserves cancellation",async()=>{
 var picker=new FakeDirectoryPicker{Result=new(root,false)};var(client,app,fake)=await Host("picker",picker:picker);await using(app){using(client){
 var result=await Post(client,"/api/directory/pick",new{directory="C:\\Previous"});Check(result.GetProperty("directory").GetString()==root&&picker.InitialDirectory=="C:\\Previous");
 picker.Result=new(null,true);result=await Post(client,"/api/directory/pick",new{directory=root});Check(result.GetProperty("cancelled").GetBoolean()&&result.GetProperty("directory").ValueKind==JsonValueKind.Null);Check(fake.Calls==0);await app.StopAsync();}}
});
await Test("Legacy encrypted state retains its journal and defaults the match field to AU_ID",async()=>{
 var directory=Path.Combine(root,"legacy");Directory.CreateDirectory(directory);
 var json="{\"formatVersion\":1,\"connection\":null,\"directory\":null,\"folderId\":\"legacy-global-folder\",\"journal\":{}}";
 File.WriteAllBytes(Path.Combine(directory,"state.dat"),Encoding.ASCII.GetBytes("FLINK1\0").Concat(new WindowsDataProtector().Protect(Encoding.UTF8.GetBytes(json))).ToArray());
 var(client,app,_)=await Host("legacy");await using(app){using(client){var state=await client.GetFromJsonAsync<JsonElement>("/api/session");Check(state.GetProperty("matchField").GetString()=="AU_ID");Check(state.GetProperty("storageError").ValueKind==JsonValueKind.Null);Check(!state.TryGetProperty("folderId",out _));await app.StopAsync();}}
});
await Test("Invalid matching fields are rejected and changing the field invalidates the analysis",async()=>{
 var(client,app,_)=await Host("invalid-field");await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});var plan=await Analyze(client);
 var invalid=await client.PostAsJsonAsync("/api/preferences",new{matchField=" "});Check(invalid.StatusCode==HttpStatusCode.BadRequest);
 await Post(client,"/api/preferences",new{matchField="OTHER_ID"});var response=await client.PostAsJsonAsync("/api/apply",new{planId=plan.GetProperty("id").GetString(),rowIds=plan.GetProperty("rows").EnumerateArray().Select(r=>r.GetProperty("id").GetString()).ToArray()});Check(response.StatusCode==HttpStatusCode.Conflict);await app.StopAsync();}}
});
await Test("Layered 2D includes both sides, masks, mechanical artwork and independent 3D position without mutating the source",()=>Sync(LayerPreviewChecks.AllLayers));
await Test("Layered 2D respects bottom pad dimensions, manual expansions, tenting, closed and disabled apertures",()=>Sync(LayerPreviewChecks.MaskGeometry));
await Test("2D and 3D preview selects the requested footprint and tessellates its embedded STEP box",async()=>{
 var directory=Path.Combine(root,"visual");Directory.CreateDirectory(directory);var path=Path.Combine(directory,"preview.PcbLib");await VisualFixture.Write(path);
 try {
 var file=PcbLibrary.Catalog(directory,CancellationToken.None).Files.Single();var row=new PlanRow("r",CsvImport.Parse(csv)[0],"c1","C","1","ready",null,file,"SOT-23",[],1);
 var preview=await new FootprintPreview().Render(row,CancellationToken.None);
 Check(preview.Name=="SOT-23"&&preview.Pads==3&&preview.RenderedModels==1,JsonSerializer.Serialize(preview with{Svg="",Glb=null}));
 Check(preview.WidthMm>3&&preview.WidthMm<3.3);Check(System.Xml.Linq.XDocument.Parse(preview.Svg).Root!.Name.LocalName=="svg");
 var glb=Convert.FromBase64String(preview.Glb!);Check(Encoding.ASCII.GetString(glb,0,4)=="glTF");
 using var json=JsonDocument.Parse(glb.AsMemory(20,BitConverter.ToInt32(glb,12)));var document=json.RootElement;
 var node=document.GetProperty("nodes").EnumerateArray().Single(n=>n.TryGetProperty("extras",out var extras)&&extras.TryGetProperty("role",out var role)&&role.GetString()=="component");
 var primitive=document.GetProperty("meshes")[node.GetProperty("mesh").GetInt32()].GetProperty("primitives")[0];
 Check(document.GetProperty("accessors")[primitive.GetProperty("indices").GetInt32()].GetProperty("count").GetInt32()==36,"Known box must have twelve triangles");
 } finally {Directory.Delete(directory,true);}
});
await Test("Absent and external 3D bodies are reported while 2D remains available",async()=>{
 var directory=Path.Combine(root,"visual-missing");Directory.CreateDirectory(directory);
 try { foreach(var kind in new[]{"none","external","extruded"}) {
 var path=Path.Combine(directory,"preview.PcbLib");await VisualFixture.Write(path,modelKind:kind);var file=PcbLibrary.Catalog(directory,CancellationToken.None).Files.Single();
 var row=new PlanRow("r",CsvImport.Parse(csv)[0],"c1","C","1","ready",null,file,"SOT-23",[],1);var preview=await new FootprintPreview().Render(row,CancellationToken.None);
 Check(preview.Svg.Contains("<svg"));if(kind=="none")Check(preview.Warnings.Contains("previewNoBody"));if(kind=="external")Check(preview.Warnings.Contains("previewMissingModels"));if(kind=="extruded")Check(preview.Extrusions.Length==1&&Math.Abs(preview.Extrusions[0].Height-1)<.001);
 }}finally{Directory.Delete(directory,true);}
});
await Test("Preview endpoint accepts only a current plan row, performs no writes and detects a changed source",async()=>{
 var saved=File.ReadAllBytes(library);await VisualFixture.Write(library);var(client,app,fake)=await Host("preview-http");
 try{await using(app){using(client){await Post(client,"/api/connect",new{name="Fixture",endpoint="fixture.altium.com",token="fixture-token"});var plan=await Analyze(client);var row=plan.GetProperty("rows")[0];
 var preview=await Post(client,"/api/preview",new{planId=plan.GetProperty("id").GetString(),rowId=row.GetProperty("id").GetString()});Check(preview.GetProperty("renderedModels").GetInt32()==1);Check(fake.Creates==0&&fake.Adds==0&&fake.Uploads==0);
 var invalid=await client.PostAsJsonAsync("/api/preview",new{planId="unknown",rowId=row.GetProperty("id").GetString()});Check(invalid.StatusCode==HttpStatusCode.Conflict);
 File.AppendAllText(library,"changed");var changed=await client.PostAsJsonAsync("/api/preview",new{planId=plan.GetProperty("id").GetString(),rowId=row.GetProperty("id").GetString()});Check(changed.StatusCode==HttpStatusCode.BadRequest);Check((await changed.Content.ReadAsStringAsync()).Contains("fileChanged"));await app.StopAsync();}}}finally{File.WriteAllBytes(library,saved);}
});
var australianDirectory = Path.Combine(root, "Australian Database");
var australianResources = Path.Combine(australianDirectory, AustralianWorkbooks.ResourcesFolder);
Directory.CreateDirectory(australianResources);
AustralianFixture.Write(australianDirectory);
await VisualFixture.Write(Path.Combine(australianResources, "multiname.PcbLib"), layers: true);
await VisualFixture.Write(Path.Combine(australianResources, "another.PcbLib"), name: "SOIC-8", modelKind: "none");

await Test("Australian XLSX joins use headers, all three footprint columns and preserve Item padding", () => Sync(() =>
{
    var sources = AustralianWorkbooks.Read(australianDirectory);
    Check(sources.Suppliers.Length == 3 && sources.Suppliers[0].Item == "00042");
    Check(sources.Definitions[0].Item == "42");
    Check(sources.Definitions[0].Footprints.SequenceEqual(new[]{"SOT-23","SOIC-8"}));
    var part = new Component("c1","Part","1"," Switch\tIC ",null,"",[],[],[]);
    var catalog = PcbLibrary.Catalog(australianResources, CancellationToken.None);
    var result = AustralianPlanner.Match(sources, [part, part with { Id = "missing", Description = "" }], catalog);
    Check(result[0].SuggestedItem == "00042" && result[0].Choices[0].Footprints.Length == 2 && result[0].Choices[0].Footprints.All(f => f.File is not null));
    Check(result[1].Status == "unmatched");
}));

await Test("Australian match blocks ambiguous descriptions and surfaces conflicting resource files", () => Sync(() =>
{
    var sources = AustralianWorkbooks.Read(australianDirectory);
    var part = new Component("c1","Part","1","switch IC",null,"",[],[],[]);
    Check(AustralianPlanner.Match(sources, [part, part with { Id = "c2" }], new([],[]))
        .All(r => r.SuggestedItem is null && r.Choices.Length == 1));
    var ambiguous = sources with { Suppliers = [.. sources.Suppliers, new("999", "Switch IC")] };
    Check(AustralianPlanner.Match(ambiguous, [part], new([],[])).Single() is { SuggestedItem: null, Choices.Length: 2 });
    var file = new LibraryFile("source","source","hash",["SOT-23"]);
    var duplicate = new LibraryFile("duplicate","duplicate","hash",["sot-23"]);
    var distinct = new LibraryFile("other","other","different",["SOT-23"]);
    var copies = AustralianPlanner.Match(sources, [part], new([file,duplicate],[])).Single();
    Check(copies.Choices[0].Footprints[0].File is not null && copies.Choices[0].Footprints[1].Reason == "fileNotFound");
    Check(AustralianPlanner.Match(sources, [part], new([file,distinct],[])).Single().Choices[0].Footprints[0].Reason == "ambiguousFile");
}));

await Test("Australian matching compares Value, metric units and shifted descriptions while rejecting conflicting ratings", () => Sync(() =>
{
    var part = new Component("c1", "Ceramic C", "1", "Capacitor ceramic SMD 0603, 50 V, X7R", null, "",
        [new("Value", "0.1µF")], [], []);
    var suppliers = new AustralianSupplier[]
    {
        new("same", "CAP CER 100NF 50V X7R 0603"),
        new("voltage", "CAP CER 100NF 25V X7R 0603"),
        new("nominal", "CAP CER 10NF 50V X7R 0603"),
        new("dielectric", "CAP CER 100NF 50V C0G 0603"),
        new("package", "CAP CER 100NF 50V X7R 1206"),
        new("similar", "CAP CER 100NF X7R")
    };
    var result = AustralianPlanner.Match(new(suppliers, []), [part], new([],[])).Single();
    Check(result.SuggestedItem == "same" && result.Choices.Select(c => c.Evidence.Item).SequenceEqual(new[]{"same","similar"}));
    Check(result.Choices[0].Evidence.Reasons.Contains("Même capacité"));
    var resistor = part with { Description = "Résistance, 1 %, 1/4 W, 0805", Parameters = [new("Value", "4K7")] };
    var resistorSuppliers = new AustralianSupplier[] { new("r","RES 4.7K OHM 0.25W 1% 0805"), new("other","RES 47K 0.25W 1% 0805") };
    result = AustralianPlanner.Match(new(resistorSuppliers, []), [resistor], new([],[])).Single();
    Check(result.Choices.Length == 1 && result.Choices[0].Evidence.Reasons.Contains("Puissance"));
}));

await Test("Australian matching distinguishes milliohms from megaohms and AC from DC", () => Sync(() =>
{
    var part = new Component("c1", "Shunt", "1", "Resistor 10 mΩ 1 W", null, "", [], [], []);
    var resistors = new AustralianSupplier[] { new("shunt", "RES 0.01 OHM 1W"), new("mega", "RES 10 MΩ 1W") };
    var result = AustralianPlanner.Match(new(resistors, []), [part], new([],[])).Single();
    Check(result.Choices.Select(c => c.Evidence.Item).SequenceEqual(new[]{"shunt"}));
    var partAc = part with { Description = "ACME123 Relay, 24 VAC", Parameters = [new("Value","ACME123")] };
    var relays = new AustralianSupplier[] { new("ac","RELAY ACME123 24VAC"), new("dc","RELAY ACME123 24VDC") };
    result = AustralianPlanner.Match(new(relays, []), [partAc], new([],[])).Single();
    Check(result.Choices.Select(c => c.Evidence.Item).SequenceEqual(new[]{"ac"}));
}));
await Test("Australian matching accepts reference formatting and keeps weak or contradictory candidates for manual comparison", () => Sync(() =>
{
    var part = new Component("c1", "BJT", "1", "NPN Bipolar Transistor", null, "",
        [new("Value", "BC847B-215")], [], [new("Nexperia", "BC847B,215")]);
    var suppliers = new AustralianSupplier[] { new("same", "TRANSISTOR NPN BC847B,215"), new("wrong", "TRANSISTOR NPN BC847C,215") };
    var result = AustralianPlanner.Match(new(suppliers, []), [part], new([],[])).Single();
    Check(result.SuggestedItem == "same" && result.Choices.Length == 1);
    var capacitor = part with { Description = "Cap Ceramic 100nF 50V X7R 0603", Parameters = [new("Value","1µF")], PartChoices = [] };
    var caps = new AustralianSupplier[] { new("desc", "CAP CER 100NF X7R 0603 50V"), new("val", "CAP CER 1UF X7R 0603 50V") };
    result = AustralianPlanner.Match(new(caps, []), [capacitor], new([],[])).Single();
    Check(result.SuggestedItem is null && result.Choices.Length == 2 &&
        result.Choices.All(c => c.Evidence.Reasons.Contains("Value et description Global divergent")));
    var weak = capacitor with { Description = "Capacitor", Parameters = [new("Value","100nF")] };
    result = AustralianPlanner.Match(new(caps, []), [weak], new([],[])).Single();
    Check(result.SuggestedItem is null && result.Choices.Length == 1);
}));
async Task<JsonElement> ScanAustralia(HttpClient client, string? directory = null)
{
    var job = await Post(client, "/api/australian/scan", new { directory = directory ?? australianDirectory });
    var done = await Poll(client, job.GetProperty("id").GetString()!);
    Check(done.GetProperty("status").GetString() == "completed", done.ToString());
    return done.GetProperty("result").Clone();
}

await Test("Australian browser workflow previews and appends two footprints for only the selected component", async () =>
{
    var (client, app, fake) = await Host("australian", new() { AustralianScenario = true, LoseParameterResponse = true });
    await using (app)
    using (client)
    {
        Check((await client.GetStringAsync("/australian")).Contains("Enrichir la bibliothèque Global"));
        await Post(client, "/api/connect", new { name = "Global", endpoint = "fixture.altium.com", token = "fixture-token" });
        var plan = await ScanAustralia(client);
        var id = plan.GetProperty("id").GetString();
        var rows = plan.GetProperty("rows");
        Check(rows.GetArrayLength() == 2 && rows[0].GetProperty("suggestedItem").GetString() == "00042" && rows[0].GetProperty("values")[0].GetString() == "Switch IC");
        Check(rows[1].GetProperty("choices")[0].GetProperty("footprints")[0].GetProperty("reason").GetString() == "fileNotFound");
        var footprint = rows[0].GetProperty("choices")[0].GetProperty("footprints")[0].GetProperty("id").GetString();
        var preview = await Post(client, "/api/australian/preview", new { planId = id, rowId = footprint });
        Check(preview.GetProperty("renderedModels").GetInt32() == 1 && preview.GetProperty("layers").GetArrayLength() > 2);
        var selection = new { planId = id, selections = new[]{new {componentId="c1",item="00042"}} };
        var verification = await Post(client, "/api/australian/verify", selection);
        var verified = await Poll(client, verification.GetProperty("id").GetString()!);
        var confirmation = verified.GetProperty("result");
        Check(verified.GetProperty("kind").GetString() == "australianVerify" &&
            verified.GetProperty("loaded").GetInt32() == 1 && verified.GetProperty("total").GetInt32() == 1);
        Check(confirmation.GetProperty("parameters").GetInt32() == 1 && confirmation.GetProperty("associations").GetInt32() == 2 &&
            confirmation.GetProperty("issues").GetArrayLength() == 0);
        Check(fake.ParameterWrites == 0 && fake.Uploads == 0 && fake.Creates == 0 && fake.Adds == 0);
        var job = await Post(client, "/api/australian/apply", selection);
        var done = await Poll(client, job.GetProperty("id").GetString()!);
        var applied = done.GetProperty("result").GetProperty("results")[0];
        Check(applied.GetProperty("status").GetString() == "completed", done.ToString());
        Check(fake.ParameterWrites == 1 && fake.Creates == 2 && fake.Adds == 2);
        Check(fake.AustralianIds["c1"] == "00042" && !fake.AustralianIds.ContainsKey("c2") && fake.Links["c2"].Count == 1);
        Check(JsonSerializer.SerializeToElement(fake.Links["c1"][0]).GetProperty("id").GetString() == "original");
        var repeated = await ScanAustralia(client);
        Check(repeated.GetProperty("rows")[0].GetProperty("status").GetString() == "noChange");
        await app.StopAsync();
    }
});

var reviewDirectory = Path.Combine(root, "Australian Review");
Directory.CreateDirectory(Path.Combine(reviewDirectory, AustralianWorkbooks.ResourcesFolder));
AustralianFixture.Write(reviewDirectory, ambiguous: true);
await Test("Australian ambiguous matches require an explicit Item and use only that Item", async () =>
{
    var (client, app, fake) = await Host("australian-review", new() { AustralianScenario = true });
    await using (app)
    using (client)
    {
        await Post(client, "/api/connect", new { name = "Global", endpoint = "fixture.altium.com", token = "fixture-token" });
        var plan = await ScanAustralia(client, reviewDirectory);
        var row = plan.GetProperty("rows")[0];
        Check(row.GetProperty("status").GetString() == "reviewRequired" && row.GetProperty("choices").GetArrayLength() == 2);
        Check(row.GetProperty("suggestedItem").ValueKind == JsonValueKind.Null && fake.ParameterWrites == 0);
        var planId = plan.GetProperty("id").GetString();
        using var rejected = await client.PostAsJsonAsync("/api/australian/apply", new { planId,
            selections = new[]{new {componentId="c1",item="not a candidate"}} });
        Check(rejected.StatusCode == HttpStatusCode.BadRequest && fake.ParameterWrites == 0);
        var action = await Post(client, "/api/australian/apply", new { planId, selections = new[]{new {componentId="c1",item="00999"}} });
        var result = await Poll(client, action.GetProperty("id").GetString()!);
        Check(result.GetProperty("result").GetProperty("results")[0].GetProperty("status").GetString() == "completed");
        Check(fake.AustralianIds["c1"] == "00999" && fake.ParameterWrites == 1 && fake.Creates == 0 && fake.Adds == 0);
        await app.StopAsync();
    }
});
await Test("Australian apply revalidates the Value used to select the Item", async () =>
{
    var fake = new FakeAltium { AustralianScenario = true };
    var (client, app, _) = await Host("australian-value-drift", fake);
    await using (app)
    using (client)
    {
        await Post(client, "/api/connect", new { name = "Global", endpoint = "fixture.altium.com", token = "fixture-token" });
        var plan = await ScanAustralia(client);
        fake.ChangedAustralianValue = true;
        var selection = new { planId = plan.GetProperty("id").GetString(), selections = new[]{new {componentId="c1",item="00042"}} };
        var verification = await Post(client, "/api/australian/verify", selection);
        var verified = await Poll(client, verification.GetProperty("id").GetString()!);
        Check(verified.GetProperty("result").GetProperty("issues")[0].GetProperty("error").GetString() == "componentChanged");
        var job = await Post(client, "/api/australian/apply", selection);
        var result = await Poll(client, job.GetProperty("id").GetString()!);
        Check(result.GetProperty("result").GetProperty("results")[0].GetProperty("error").GetString() == "componentChanged");
        Check(fake.ParameterWrites == 0 && fake.Creates == 0 && fake.Adds == 0);
        await app.StopAsync();
    }
});
await Test("Australian import rejects an incomplete inventory, a conflicting AUS_ID and a forged selection", async () =>
{
    var fake = new FakeAltium { AustralianScenario = true, PartialInventory = true };
    fake.AustralianIds["c1"] = "different";
    var (client, app, _) = await Host("australian-block", fake);
    await using (app)
    using (client)
    {
        await Post(client, "/api/connect", new { name = "Global", endpoint = "fixture.altium.com", token = "fixture-token" });
        var plan = await ScanAustralia(client);
        Check(plan.GetProperty("rows")[0].GetProperty("status").GetString() == "parameterConflict");
        var response = await client.PostAsJsonAsync("/api/australian/apply", new { planId = plan.GetProperty("id").GetString(), selections = new[]{new {componentId="c2",item="00043"}} });
        Check(response.StatusCode == HttpStatusCode.Conflict);
        fake.PartialInventory = false;
        plan = await ScanAustralia(client);
        foreach (var target in new[]{"c1","unknown"})
        {
            response = await client.PostAsJsonAsync("/api/australian/apply", new { planId = plan.GetProperty("id").GetString(), selections = new[]{new {componentId=target,item="00042"}} });
            Check(response.StatusCode == HttpStatusCode.BadRequest);
        }
        Check(fake.ParameterWrites == 0 && fake.Creates == 0 && fake.Adds == 0);
        await app.StopAsync();
    }
});

async Task<JsonElement> ApplyAustralianSelection(HttpClient client, JsonElement plan, params AustralianSelection[] selections)
{
    var action = await Post(client, "/api/australian/apply", new { planId=plan.GetProperty("id").GetString(), selections });
    var done = await Poll(client, action.GetProperty("id").GetString()!);
    return done.GetProperty("result").GetProperty("results").Clone();
}

await Test("Blank AUS_ID can be replaced at item or revision level while preserving typed parameters", async () =>
{
    foreach (var revision in new[] { false, true })
    {
        var fake = new FakeAltium { AustralianScenario=true, BlankItemAusId=!revision, BlankRevisionAusId=revision };
        var (client, app, _) = await Host("australian-empty-"+revision, fake);
        await using (app)
        using (client)
        {
            await Post(client, "/api/connect", new {name="Global",endpoint="fixture.altium.com",token="fixture-token"});
            var plan = await ScanAustralia(client);
            var row = plan.GetProperty("rows")[0];
            var choice = row.GetProperty("choices")[0];
            Check(row.GetProperty("currentAusId").ValueKind == JsonValueKind.Null && choice.GetProperty("setAusId").GetBoolean());
            Check(choice.GetProperty("newRevision").GetBoolean() == revision);
            var results = await ApplyAustralianSelection(client, plan, new AustralianSelection("c1","00042"));
            Check(results[0].GetProperty("status").GetString() == "completed", results.ToString());
            Check(fake.RevisionWrites == (revision ? 1 : 0) && fake.ParameterWrites == 1 && fake.Adds == 2);
            Check(fake.Links[revision ? "c1-new" : "c1"].Count == 3);
            var repeated = await ScanAustralia(client);
            Check(repeated.GetProperty("rows")[0].GetProperty("currentAusId").GetString() == "00042");
            await app.StopAsync();
        }
    }
});

await Test("Existing AUS_ID is displayed independently of a suggested Item, including conflict and no match", () => Sync(() =>
{
    var input = AustralianWorkbooks.Read(australianDirectory);
    var component = new Component("c1","Global","R1","Switch IC",null,"",[],[new("AUS_ID","current")],[]);
    var rows = AustralianPlanner.Match(input, [component, component with {Id="c2",Description="unrelated"}], new([],[]));
    Check(rows.All(r => r.CurrentAusId == "current") && rows[1].Status == "unmatched");
}));

await Test("Australian release ignores a deleted prior asset and reuses the verified replacement across folders", async () =>
{
    var sharedRoot = Path.Combine(root,"Australian Shared");
    var sharedLibrary = Path.Combine(sharedRoot,AustralianWorkbooks.ResourcesFolder);
    Directory.CreateDirectory(sharedLibrary);
    AustralianFixture.Write(sharedRoot, shared:true);
    foreach(var path in Directory.GetFiles(australianResources,"*.PcbLib"))
        File.Copy(path,Path.Combine(sharedLibrary,Path.GetFileName(path)));
    var fake = new FakeAltium { AustralianScenario=true, FootprintFolders=[new("fp-folder","Models/Footprints/One"),new("fp-other","Models/Footprints/Two")] };
    fake.Links["c2"][0]=new{id="original-other",name="PCC-002-000005-2",folder=new{folderId="fp-other",path="Models/Footprints/Two"}};
    fake.AddDeletedAssociation("c1","SOT-23","old-deleted");
    var connection = new WorkspaceConnection(new("workspace","Global","https://fixture.altium.com/api/graphql",2,[]),"fixture-token");
    var file = PcbLibrary.Catalog(sharedLibrary,CancellationToken.None).Files.Single(f=>f.Names.Contains("SOT-23"));
    var row = new PlanRow("fixture",new(0,"00042","Switch IC","","","","SOT-23"),"c1","First","1","ready",null,file,"SOT-23",[],1);
    var key = ImportSession.AssetKey(connection,"fp-folder",row);
    using(var store=new LocalStore(Path.Combine(root,"australian-reuse-across-folders")))
    {
        store.Save(new(1,connection,null,null,new Dictionary<string,JournalEntry>
        {
            [key]=new(key,connection.Info.Endpoint,"fp-folder","created","old-deleted","SOT-23",DateTimeOffset.UtcNow),
            [key+":c1"]=new(key+":c1",connection.Info.Endpoint,"fp-folder","complete","old-deleted","SOT-23",DateTimeOffset.UtcNow)
        }));
    }
    var (client, app, _) = await Host("australian-reuse-across-folders", fake);
    await using (app)
    using (client)
    {
        await Post(client, "/api/connect", new {name="Global",endpoint="fixture.altium.com",token=""});
        var plan = await ScanAustralia(client, sharedRoot);
        Check(plan.GetProperty("deletedFootprints").GetInt32() == 1);
        var results = await ApplyAustralianSelection(client, plan, new("c1","00042"), new("c2","00043"));
        Check(results.EnumerateArray().All(r=>r.GetProperty("status").GetString()=="completed"), results.ToString());
        Check(fake.Uploads == 6 && fake.Creates == 2 && fake.Adds == 3 && fake.RemovedLinks == 1);
        Check(fake.PublishedNames.SequenceEqual(new[]{"PCC-003-0062","PCC-003-0063"}));
        var reused = results[1].GetProperty("footprints")[0];
        Check(reused.GetProperty("status").GetString()=="reused" &&
            reused.GetProperty("footprintId").GetString()==results[0].GetProperty("footprints")[0].GetProperty("footprintId").GetString());
        await app.StopAsync();
    }
});

await Test("Australian release retries a saved revision without reimport and links verified ZIP data without thumbnails", async () =>
{
    var fake = new FakeAltium { AustralianScenario=true, OmitPublishedPreviews=true, ZipReleaseData=true, ReleaseDataUnavailable=true };
    var (client, app, _) = await Host("australian-no-remote-preview", fake);
    await using (app)
    using (client)
    {
        await Post(client, "/api/connect", new {name="Global",endpoint="fixture.altium.com",token="fixture-token"});
        var plan = await ScanAustralia(client);
        var selection = new AustralianSelection("c1", "00042");
        var results = await ApplyAustralianSelection(client, plan, selection);
        Check(results[0].GetProperty("status").GetString()=="partial" &&
            results[0].GetProperty("footprints").EnumerateArray().All(f=>f.GetProperty("error").GetString()=="footprintReleaseUnverified"),results.ToString());
        Check(fake.Creates==2 && fake.Adds==0);
        fake.ReleaseDataUnavailable = false;
        var createdIds = results[0].GetProperty("footprints").EnumerateArray().Select(f => f.GetProperty("footprintId").GetString()).ToArray();
        fake.AddExistingAustralianAssociation("c1", createdIds[0]!);
        plan = await ScanAustralia(client);
        var statuses = plan.GetProperty("rows")[0].GetProperty("choices")[0].GetProperty("footprints").EnumerateArray()
            .Select(f => f.GetProperty("status").GetString());
        Check(statuses.SequenceEqual(new[]{"alreadyLinked","ready"}));
        var resumed = await ApplyAustralianSelection(client, plan, selection);
        Check(resumed[0].GetProperty("status").GetString()=="completed", resumed.ToString());
        var resumedFootprints = resumed[0].GetProperty("footprints");
        Check(resumedFootprints.GetArrayLength() == 1 && resumedFootprints[0].GetProperty("footprintId").GetString() == createdIds[1]);
        Check(fake.Creates == 2 && fake.Uploads == 6 && fake.Adds == 1 && fake.Links["c1"].Count == 3);
        await app.StopAsync();
    }
});

await Test("Australian host reuses encrypted token after restart without returning it to the browser", async () =>
{
    const string directory = "australian-token-restart";
    var (first, original, _) = await Host(directory);
    await using (original)
    using (first)
    {
        await Post(first, "/api/connect", new {name="Global",endpoint="fixture.altium.com",token="fixture-token"});
        await original.StopAsync();
    }
    var (reopened, restarted, _) = await Host(directory);
    await using (restarted)
    using (reopened)
    {
        var session = await reopened.GetFromJsonAsync<JsonElement>("/api/session");
        Check(session.GetProperty("hasSavedToken").GetBoolean() && !session.GetProperty("connected").GetBoolean());
        Check(!session.GetRawText().Contains("fixture-token", StringComparison.Ordinal));
        var endpoint = session.GetProperty("connection").GetProperty("endpoint").GetString();
        using var mismatch = await reopened.PostAsJsonAsync("/api/connect", new {name="Global",endpoint="other.altium.com",token=""});
        Check(mismatch.StatusCode == HttpStatusCode.BadRequest);
        await Post(reopened, "/api/connect", new {name="Global",endpoint,token=""});
        var connected = await reopened.GetFromJsonAsync<JsonElement>("/api/session");
        Check(connected.GetProperty("connected").GetBoolean() && connected.GetProperty("hasSavedToken").GetBoolean());
        Check(!connected.GetRawText().Contains("fixture-token", StringComparison.Ordinal));
        await restarted.StopAsync();
    }
});
if (Environment.GetEnvironmentVariable("AUSTRALIAN_IMPORT_CHECK_DIR") is { Length: > 0 } realDirectory)
{
    await Test("Read-only verification of the supplied Australian workbooks and resource library", async () =>
    {
        var sources = AustralianWorkbooks.Read(realDirectory);
        var catalog = PcbLibrary.Catalog(Path.Combine(realDirectory, AustralianWorkbooks.ResourcesFolder), CancellationToken.None);
        var descriptions = sources.Suppliers.GroupBy(r => AustralianPlanner.DescriptionKey(r.Description), AustralianPlanner.Descriptions)
            .Select((group,i) => new Component("fixture-" + i, "Fixture", "1", group.Key, null, "", [], [], [])).ToArray();
        var candidates = AustralianPlanner.Match(sources, descriptions, catalog);
        var resources = candidates.SelectMany(row => row.Choices).SelectMany(choice => choice.Footprints).Where(footprint => footprint.File is not null).ToArray();
        Check(sources.Suppliers.Length > 0 && sources.Definitions.Length > 0 && catalog.Files.Length > 0 && resources.Length > 0);
        var previews = 0;
        foreach (var footprint in resources.DistinctBy(f => f.InternalName).Take(12))
        {
            try { var rendered = await new FootprintPreview().Render(footprint, CancellationToken.None); if (rendered.Svg.Contains("<svg")) previews++; }
            catch (AppException) { }
        }
        Check(previews > 0);
        Console.WriteLine($"Australian input check: {sources.Suppliers.Length} supplier rows, {sources.Definitions.Length} definition rows, " +
            $"{catalog.Files.Length} indexed libraries, {catalog.Warnings.Length} unreadable, {resources.Length} resolved footprint references, {previews}/12 sample previews.");
    });
}

if (args.Contains("--australian-preview"))
{
    var (client, app, _) = await Host("australian-browser", new() { AustralianScenario = true });
    await using (app)
    using (client)
    {
        await Post(client, "/api/connect", new { name = "Global fixture", endpoint = "fixture.altium.com", token = "fixture-token" });
        await ScanAustralia(client, reviewDirectory);
        Console.WriteLine("AUSTRALIAN PREVIEW " + client.BaseAddress + "australian#session=" + AppHost.SessionKey(app));
        await app.WaitForShutdownAsync();
    }
}
var renderFixture=Path.Combine(Environment.CurrentDirectory,".artifacts","render-input.PcbLib");Directory.CreateDirectory(Path.GetDirectoryName(renderFixture)!);await VisualFixture.Write(renderFixture);
if(args.Contains("--preview"))
{
 var nested=Path.Combine(root,"local-libraries","Transistors");Directory.CreateDirectory(nested);File.Move(library,Path.Combine(nested,"source.PcbLib"));
 await VisualFixture.Write(Path.Combine(nested,"source.PcbLib"), layers:true);
 File.WriteAllText(Path.Combine(root,"input.csv"),csv);
 var(client,app,_)=await Host("preview",picker:new(){Result=new(root,false)});await using(app){using(client){
 await Post(client,"/api/connect",new{name="SIMULATION — Fixture workspace",endpoint="fixture.altium.com",token="fixture-token"});await Analyze(client);
 Console.WriteLine("PREVIEW "+client.BaseAddress+"#session="+AppHost.SessionKey(app));
 await app.WaitForShutdownAsync();}}
}
}
finally{Directory.Delete(root,true);}
Console.WriteLine($"{passed} passed, {failed} failed");Environment.ExitCode=failed==0?0:1;
