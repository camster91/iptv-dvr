var cases = ProviderDispatchAuthorityTests.Cases().ToArray();
foreach (var (name,test) in cases) { test(); Console.WriteLine("PASS " + name); }
Console.WriteLine("Existing native authority cases passed: " + cases.Length);
