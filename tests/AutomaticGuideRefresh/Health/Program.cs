using Dvr.Host;
using Microsoft.Extensions.Configuration;
using System.Text.Json;

var root = Path.Combine(Path.GetTempPath(), "guide-refresh-health-" + Guid.NewGuid().ToString("N"));
var names = new[] { "DVR_STATE_ROOT", "DVR_MEDIA_ROOT", "DVR_TEST_FAKE_SECRET_STORE", "DVR_TEST_SKIP_ACL", "DVR_TEST_FAKE_ACL" };
var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
try
{
    foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
    var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
        ["Dvr:StateRoot"] = Path.Combine(root,"state"), ["Dvr:MediaRoot"] = Path.Combine(root,"media")
    }).Build();
    using var store = new DvrStore(config);
    store.Db.Execute("INSERT INTO sources(id,name,enabled,last_import_ms) VALUES('fresh','Fresh',1,?)", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    store.Db.Execute("INSERT INTO sources(id,name,enabled,last_import_ms) VALUES('stale','Stale',1,NULL)");
    var dto = JsonSerializer.SerializeToElement(ControlReadModels.Health(store,new StorageGate(store),config));
    if (!dto.GetProperty("staleGuide").GetBoolean()) throw new Exception("healthy-provider-masks-stale-enabled-provider");
    Console.WriteLine("PASS any-stale-enabled-provider-not-masked");
    store.Db.Execute("UPDATE sources SET enabled=0 WHERE id='stale'");
    dto = JsonSerializer.SerializeToElement(ControlReadModels.Health(store,new StorageGate(store),config));
    if (dto.GetProperty("staleGuide").GetBoolean()) throw new Exception("disabled-stale-provider-counted");
    Console.WriteLine("PASS disabled-stale-provider-ignored");
}
finally
{
    foreach (var name in names) Environment.SetEnvironmentVariable(name,saved[name]);
    if (Directory.Exists(root)) Directory.Delete(root,true);
    Console.WriteLine("cleanupVerified=" + !Directory.Exists(root));
}
