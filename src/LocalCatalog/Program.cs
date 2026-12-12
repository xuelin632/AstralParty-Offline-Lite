using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

// Only the bundled snapshot is served. No upstream HTTP, credentials or user-selected paths.
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(options => {
    options.Listen(IPAddress.Loopback, 18842);
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 0;
    options.Limits.MaxConcurrentConnections = 24;
});
var app = builder.Build();
var snapshot = Path.Combine(AppContext.BaseDirectory, "Snapshot");
byte[] Load(string name, string expected) {
    var bytes = File.ReadAllBytes(Path.Combine(snapshot, name));
    if (Convert.ToHexString(SHA256.HashData(bytes)) != expected)
        throw new InvalidDataException("Snapshot mismatch: " + name);
    return bytes;
}
var pins = File.ReadAllLines(Path.Combine(snapshot, "local.sha256"));
if (pins.Length != 2) throw new InvalidDataException("Invalid local snapshot");
var hash = Load("catalog_3.3.0.hash",pins[0]);
var catalog = Load("catalog_3.3.0.json",pins[1]);
const string origin = "http://127.0.0.1:18842";
var info = JsonSerializer.SerializeToUtf8Bytes(new {
    version = "3.3.0", sourceUrl = origin, sdkVersion = "3.3.0",
    serverUrl = "127.0.0.1:8800", noticeUrl = origin,
    isAuditMode = false, isAngelMode = false, EnableHttps = false, EnableLogUpload = false
});
app.MapGet("/api/hotaddressExtend/get", () => Results.Bytes(info,"application/json"));
app.MapGet("/api/hotaddressServer/get", () => Results.Bytes(info,"application/json"));
app.MapGet("/catalog_3.3.0.hash", () => Results.Bytes(hash,"text/plain"));
app.MapGet("/catalog_3.3.0.json", () => Results.Bytes(catalog,"application/json"));
app.MapGet("/health", () => "AstralParty.LocalCatalog/3.3.0");
app.Run();
