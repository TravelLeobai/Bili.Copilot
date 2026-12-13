using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

var modelPath = args.Length > 0 ? args[0] : @"E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2\src\Desktop\BiliCopilot.UI\Assets\libmpv\x64\models\rife.onnx";
Console.WriteLine($"model={Path.GetFileName(modelPath)}");

var so = new SessionOptions();
so.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
string ep = "CPU";
if (Environment.GetEnvironmentVariable("RIFE_CPU") == "1") { ep = "CPU(forced)"; } else { try { so.AppendExecutionProvider_DML(0); ep = "DML"; } catch (Exception ex) { Console.WriteLine("DML unavailable: " + ex.Message); } }
Console.WriteLine($"EP={ep}");

using var session = new InferenceSession(modelPath, so);
foreach (var kv in session.InputMetadata)
    Console.WriteLine($"IN  {kv.Key} dims=[{string.Join(",", kv.Value.Dimensions)}] {kv.Value.ElementType}");
foreach (var kv in session.OutputMetadata)
    Console.WriteLine($"OUT {kv.Key} dims=[{string.Join(",", kv.Value.Dimensions)}] {kv.Value.ElementType}");

var first = session.InputMetadata.First();
int H = args.Length > 1 ? int.Parse(args[1]) : 1080;
int W = args.Length > 2 ? int.Parse(args[2]) : 1920;
var dimSrc = first.Value.Dimensions;
var dims = dimSrc.Select((d, i) => d > 0 ? d : (i == dimSrc.Length - 1 ? W : H)).ToArray();
var total = dims.Aggregate(1, (a, b) => a * b);
Console.WriteLine($"input dims=[{string.Join(",", dims)}] floats={total} bytes={total * 4L}");

var inputName = first.Key;
var src = new float[total];
for (int i = 0; i < total; i++) src[i] = (i % 255) / 255f;

double[] fill = new double[20], run = new double[20], read = new double[20];
int n = 0;
for (int iter = 0; iter < 3 + 15; iter++)
{
    var sw = Stopwatch.StartNew();
    var tensor = new DenseTensor<float>(src, dims);
    var tFill = sw.Elapsed.TotalMilliseconds;

    sw.Restart();
    using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
    var tRun = sw.Elapsed.TotalMilliseconds;

    sw.Restart();
    double sum = 0;
    foreach (var res in results) { var t = res.AsTensor<float>(); foreach (var v in t) sum += v; }
    var tRead = sw.Elapsed.TotalMilliseconds;

    if (iter >= 3) { fill[n] = tFill; run[n] = tRun; read[n] = tRead; n++; }
    if (iter == 3) Console.WriteLine($"warmup done (sink={sum:F1})");
}

static string Stat(double[] a)
{
    var s = a.OrderBy(x => x).ToArray();
    var med = s[s.Length / 2];
    var p95 = s[(int)Math.Min(s.Length - 1, Math.Ceiling(s.Length * 0.95) - 1)];
    return $"median={med:F2}ms p95={p95:F2}ms min={s[0]:F2} max={s[^1]:F2}";
}
Console.WriteLine($"FILL(Pack)  {Stat(fill)}");
Console.WriteLine($"RUN(infer)  {Stat(run)}");
Console.WriteLine($"READ(Unpack){Stat(read)}");
Console.WriteLine($"TOTAL       median={fill.OrderBy(x=>x).ToArray()[7] + run.OrderBy(x=>x).ToArray()[7] + read.OrderBy(x=>x).ToArray()[7]:F2}ms");
