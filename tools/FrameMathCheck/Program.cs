using System.Reflection;

// Checks the shipped PresentMonService frame maths against a synthetic frame-generation stream:
// a game rendering 60 fps with 2x frame generation presents 120 frames/s, alternating
// Application / Synthetic with 8.333 ms between presents.
string exe = args.Length > 0 ? args[0] :
    Path.Combine(Path.GetTempPath(), "strata_build", "OpenOverlay.dll");
if (!File.Exists(exe))
{
    Console.WriteLine("Build the overlay first (dotnet build StrataHud/StrataHud.csproj -c Release -o %TEMP%\\strata_build). Got: " + exe);
    return 1;
}

var asm = Assembly.LoadFrom(exe);
var svc = asm.GetType("StrataHud.Services.PresentMonService")!;
var frameT = svc.GetNestedType("Frame", BindingFlags.Public)!;
var ctor = frameT.GetConstructor(new[] { typeof(double), typeof(double), typeof(bool) })!;
var rendered = svc.GetMethod("RenderedIntervals", BindingFlags.NonPublic | BindingFlags.Static)!;

object MakeFrame(double ms, bool generated) => ctor.Invoke(new object[] { ms, double.NaN, generated });

object MakeList() => Activator.CreateInstance(typeof(List<>).MakeGenericType(frameT))!;

void Add(object list, object frame) =>
    list.GetType().GetMethod("Add")!.Invoke(list, new[] { frame });

object Run(object list) => rendered.Invoke(null, new[] { list })!;

double Avg(object list) => ((System.Collections.IEnumerable)list).Cast<double>().Average();
int Count(object list) => ((System.Collections.IEnumerable)list).Cast<double>().Count();

double AvgMs(object list)
{
    var ms = frameT.GetField("Ms")!;
    var gen = frameT.GetField("Generated")!;
    double sum = 0; int n = 0;
    foreach (object f in (System.Collections.IEnumerable)list) { sum += (double)ms.GetValue(f)!; n++; }
    return n == 0 ? 0 : sum / n;
}

int GeneratedCount(object list)
{
    var gen = frameT.GetField("Generated")!;
    int n = 0;
    foreach (object f in (System.Collections.IEnumerable)list) if ((bool)gen.GetValue(f)!) n++;
    return n;
}

// 2x frame generation: 60 rendered frames, 120 presents, 8.333 ms apart.
var gen = MakeList();
for (int i = 0; i < 120; i++) Add(gen, MakeFrame(1000.0 / 120.0, i % 2 == 1));
var genRendered = Run(gen);
Console.WriteLine($"2x FG: presents={Count(gen)} generated={GeneratedCount(gen)} displayed avg={AvgMs(gen):F2} ms -> {1000 / AvgMs(gen):F1} fps");
Console.WriteLine($"2x FG: rendered intervals={Count(genRendered)} rendered avg={Avg(genRendered):F2} ms -> {1000 / Avg(genRendered):F1} fps");

// 3x frame generation: 40 rendered frames, 120 presents.
var gen3 = MakeList();
for (int i = 0; i < 120; i++) Add(gen3, MakeFrame(1000.0 / 120.0, i % 3 != 0));
var gen3Rendered = Run(gen3);
Console.WriteLine($"3x FG: rendered intervals={Count(gen3Rendered)} avg={Avg(gen3Rendered):F2} ms -> rendered {1000 / Avg(gen3Rendered):F1} fps");

// No frame generation: every present is the game's own frame.
var plain = MakeList();
for (int i = 0; i < 120; i++) Add(plain, MakeFrame(1000.0 / 120.0, false));
var plainRendered = Run(plain);
Console.WriteLine($"No FG: rendered intervals={Count(plainRendered)} avg={Avg(plainRendered):F2} ms -> rendered {1000 / Avg(plainRendered):F1} fps");
return 0;
