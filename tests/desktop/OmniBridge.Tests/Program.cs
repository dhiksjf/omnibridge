using System.Text;
using OmniBridge.Tests;

// Dependency-free test runner: prints one line per test, exits non-zero when anything failed.
try { Console.OutputEncoding = new UTF8Encoding(false); } catch { /* no console */ }

Console.WriteLine("OmniBridge.Core tests");
Console.WriteLine($"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} on {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
Console.WriteLine($"Workspace: {AppContext.BaseDirectory}");
Console.WriteLine();

SecurityTests.Register();
Console.WriteLine();
CommandTests.Register();
Console.WriteLine();
OperationTests.Register();
Console.WriteLine();
TaskEngineTests.Register();
Console.WriteLine();

return T.Finish();
