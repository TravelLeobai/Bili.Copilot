#nullable enable
using System.Diagnostics;
using System.Globalization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

const string DefaultModel =
    @"E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2\src\Desktop\BiliCopilot.UI\Assets\libmpv\x64\models\rife_lite.onnx";

if (!TryParseArgs(args, out var opts))
{
    PrintUsage();
    return 1;
}

if (opts.ShowHelp)
{
    PrintUsage();
    return 0;
}

if (!File.Exists(opts.ModelPath))
{
    Console.Error.WriteLine($"Model not found: {opts.ModelPath}");
    return 2;
}

Console.WriteLine($"model={Path.GetFileName(opts.ModelPath)} ({new FileInfo(opts.ModelPath).Length / (1024.0 * 1024.0):F2} MB)");
Console.WriteLine($"size={opts.Height}x{opts.Width} warmup={opts.Warmup} iters={opts.Iters} iobind={opts.UseIoBind} gpu={opts.GpuId}");

using var session = CreateSession(opts.ModelPath, opts.ForceCpu, opts.GpuId, out var ep);
Console.WriteLine($"EP={ep}");

foreach (var kv in session.InputMetadata)
{
    Console.WriteLine($"IN  {kv.Key} dims=[{string.Join(",", kv.Value.Dimensions)}] {kv.Value.ElementType}");
}

foreach (var kv in session.OutputMetadata)
{
    Console.WriteLine($"OUT {kv.Key} dims=[{string.Join(",", kv.Value.Dimensions)}] {kv.Value.ElementType}");
}

var inputMeta = session.InputMetadata.First();
var outputMeta = session.OutputMetadata.First();
var inputName = inputMeta.Key;
var outputName = outputMeta.Key;

var inDimsInt = ResolveDims(inputMeta.Value.Dimensions, opts.Height, opts.Width);
var inDimsLong = inDimsInt.Select(d => (long)d).ToArray();
var outDimsInt = ResolveDims(outputMeta.Value.Dimensions, opts.Height, opts.Width);
var outDimsLong = outDimsInt.Select(d => (long)d).ToArray();
var totalIn = inDimsInt.Aggregate(1, (a, b) => a * b);
var totalOut = outDimsInt.Aggregate(1, (a, b) => a * b);
Console.WriteLine($"input dims=[{string.Join(",", inDimsInt)}] floats={totalIn} bytes={totalIn * 4L}");

var src = BuildRealisticRifeInput(inDimsInt[1], opts.Height, opts.Width);

float[]? outputData = null;
try
{
    if (opts.UseIoBind)
    {
        outputData = BenchmarkIoBinding(
            session,
            ep,
            opts.GpuId,
            opts.DmlOut,
            inputName,
            outputName,
            src,
            inDimsLong,
            outDimsLong,
            totalOut,
            opts.Warmup,
            opts.Iters);
        if (opts.DmlOut && !string.IsNullOrWhiteSpace(opts.CompareModelPath))
        {
            outputData = RunOnce(session, inputName, outputName, src, inDimsLong, outDimsLong, totalOut);
        }
    }
    else
    {
        outputData = BenchmarkStandardRun(session, inputName, src, inDimsInt, totalOut, opts.Warmup, opts.Iters);
    }
}
catch (OnnxRuntimeException ex)
{
    Console.Error.WriteLine($"Inference failed at {opts.Height}x{opts.Width}: {ex.Message}");
    if (opts.Height % 16 != 0 || opts.Width % 16 != 0)
    {
        Console.Error.WriteLine(
            $"Note: RIFE ONNX requires H and W divisible by 16 (got {opts.Height}x{opts.Width}). " +
            "In production, vf_rife applies model-padding=32 to pad 1920x1080 -> 1920x1088.");
    }

    return 3;
}

if (!string.IsNullOrWhiteSpace(opts.CompareModelPath))
{
    if (!File.Exists(opts.CompareModelPath))
    {
        Console.Error.WriteLine($"Compare baseline model not found: {opts.CompareModelPath}");
        return 4;
    }

    session.Dispose();
    using var baseSession = CreateSession(opts.CompareModelPath, opts.ForceCpu, opts.GpuId, out _);
    var baseInName = baseSession.InputMetadata.First().Key;
    var baseOutName = baseSession.OutputMetadata.First().Key;
    var baseOut = RunOnce(baseSession, baseInName, baseOutName, src, inDimsLong, outDimsLong, totalOut);
    ReportAccuracy(Path.GetFileName(opts.CompareModelPath), baseOut, Path.GetFileName(opts.ModelPath), outputData);
}

return 0;

static InferenceSession CreateSession(string modelPath, bool forceCpu, int gpuId, out string ep)
{
    var so = new SessionOptions
    {
        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
    };

    ep = "CPU";
    if (forceCpu || Environment.GetEnvironmentVariable("RIFE_CPU") == "1")
    {
        ep = "CPU(forced)";
    }
    else
    {
        try
        {
            so.AppendExecutionProvider_DML(gpuId);
            ep = $"DML(gpu={gpuId})";
        }
        catch (Exception ex)
        {
            Console.WriteLine("DML unavailable: " + ex.Message);
        }
    }

    return new InferenceSession(modelPath, so);
}

static int[] ResolveDims(int[] dimSrc, int height, int width)
{
    return dimSrc.Select((d, i) =>
    {
        if (d > 0)
        {
            return d;
        }

        return i == dimSrc.Length - 1 ? width : height;
    }).ToArray();
}

static float[] BuildRealisticRifeInput(int channels, int height, int width)
{
    var plane = height * width;
    var data = new float[channels * plane];

    // Deterministic smooth synthetic frame pair so optical flow + GridSample accuracy is meaningful.
    var rng = new Random(42);
    var coarseH = Math.Max(1, height / 4);
    var coarseW = Math.Max(1, width / 4);
    var coarse = new float[3 * coarseH * coarseW];
    for (var i = 0; i < coarse.Length; i++)
    {
        coarse[i] = (float)rng.NextDouble();
    }

    for (var c = 0; c < Math.Min(3, channels); c++)
    {
        var chBase = c * plane;
        var chNext = (c + 3) * plane;
        for (var y = 0; y < height; y++)
        {
            var cy = Math.Min(coarseH - 1, y / 4);
            var rowOff = y * width;
            var coarseRow = (c * coarseH + cy) * coarseW;
            for (var x = 0; x < width; x++)
            {
                var cx = Math.Min(coarseW - 1, x / 4);
                var val = coarse[coarseRow + cx];
                data[chBase + rowOff + x] = val;
                if (c + 3 < channels)
                {
                    var shiftedX = (x + 8) % width;
                    data[chNext + rowOff + shiftedX] = val;
                }
            }
        }
    }

    if (channels > 6)
    {
        Array.Fill(data, 0.5f, 6 * plane, plane);
    }

    if (channels > 8)
    {
        var gxOff = 7 * plane;
        var gyOff = 8 * plane;
        var invW = width > 1 ? 2.0f / (width - 1) : 0.0f;
        var invH = height > 1 ? 2.0f / (height - 1) : 0.0f;
        for (var y = 0; y < height; y++)
        {
            var ny = -1.0f + y * invH;
            var rowOff = y * width;
            for (var x = 0; x < width; x++)
            {
                data[gxOff + rowOff + x] = -1.0f + x * invW;
                data[gyOff + rowOff + x] = ny;
            }
        }
    }

    if (channels > 10)
    {
        Array.Fill(data, width > 1 ? 2.0f / (width - 1) : 0.0f, 9 * plane, plane);
        Array.Fill(data, height > 1 ? 2.0f / (height - 1) : 0.0f, 10 * plane, plane);
    }

    return data;
}

static float[] BenchmarkIoBinding(
    InferenceSession session,
    string ep,
    int gpuId,
    bool dmlOut,
    string inputName,
    string outputName,
    float[] src,
    long[] inDims,
    long[] outDims,
    int totalOut,
    int warmup,
    int iters)
{
    var fill = new double[iters];
    var run = new double[iters];
    var read = new double[iters];
    var dst = new float[totalOut];

    using var ioBinding = session.CreateIoBinding();
    using var runOptions = new RunOptions();
    var cpuMem = OrtMemoryInfo.DefaultInstance;
    using var inputOrt = OrtValue.CreateTensorValueFromMemory(cpuMem, src.AsMemory(), inDims);

    var useDeviceOut = dmlOut && ep.StartsWith("DML", StringComparison.Ordinal);
    using var dmlMem = useDeviceOut ? new OrtMemoryInfo("DML", OrtAllocatorType.DeviceAllocator, gpuId, OrtMemType.Default) : null;
    using var cpuOutOrt = useDeviceOut ? null : OrtValue.CreateTensorValueFromMemory(cpuMem, dst.AsMemory(), outDims);

    ioBinding.BindInput(inputName, inputOrt);
    if (useDeviceOut && dmlMem is not null)
    {
        ioBinding.BindOutputToDevice(outputName, dmlMem);
    }
    else if (cpuOutOrt is not null)
    {
        ioBinding.BindOutput(outputName, cpuOutOrt);
    }

    for (var iter = 0; iter < warmup + iters; iter++)
    {
        var sw = Stopwatch.StartNew();
        ioBinding.BindInput(inputName, inputOrt);
        ioBinding.SynchronizeBoundInputs();
        var tFill = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        session.RunWithBinding(runOptions, ioBinding);
        ioBinding.SynchronizeBoundOutputs();
        var tRun = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        double sum = 0;
        if (!useDeviceOut)
        {
            for (var i = 0; i < dst.Length; i += 64)
            {
                sum += dst[i];
            }
        }

        var tRead = sw.Elapsed.TotalMilliseconds;

        if (iter >= warmup)
        {
            var idx = iter - warmup;
            fill[idx] = tFill;
            run[idx] = tRun;
            read[idx] = tRead;
        }

        if (iter == warmup)
        {
            Console.WriteLine(useDeviceOut ? "warmup done (dml-out)" : $"warmup done (sample_sink={sum:F2})");
        }
    }

    PrintStats(fill, run, read);
    return dst;
}

static float[] BenchmarkStandardRun(
    InferenceSession session,
    string inputName,
    float[] src,
    int[] inDims,
    int totalOut,
    int warmup,
    int iters)
{
    var fill = new double[iters];
    var run = new double[iters];
    var read = new double[iters];
    var dst = new float[totalOut];

    for (var iter = 0; iter < warmup + iters; iter++)
    {
        var sw = Stopwatch.StartNew();
        var tensor = new DenseTensor<float>(src, inDims);
        var inputs = new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) };
        var tFill = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        using var results = session.Run(inputs);
        var tRun = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        double sum = 0;
        var outTensor = results.First().AsTensor<float>();
        var span = outTensor is DenseTensor<float> dt ? dt.Buffer.Span : outTensor.ToArray().AsSpan();
        if (iter == warmup + iters - 1)
        {
            span.CopyTo(dst);
        }

        for (var i = 0; i < span.Length; i += 64)
        {
            sum += span[i];
        }

        var tRead = sw.Elapsed.TotalMilliseconds;

        if (iter >= warmup)
        {
            var idx = iter - warmup;
            fill[idx] = tFill;
            run[idx] = tRun;
            read[idx] = tRead;
        }

        if (iter == warmup)
        {
            Console.WriteLine($"warmup done (sample_sink={sum:F2})");
        }
    }

    PrintStats(fill, run, read);
    return dst;
}

static float[] RunOnce(
    InferenceSession session,
    string inputName,
    string outputName,
    float[] src,
    long[] inDims,
    long[] outDims,
    int totalOut)
{
    var dst = new float[totalOut];
    using var ioBinding = session.CreateIoBinding();
    using var runOptions = new RunOptions();
    var cpuMem = OrtMemoryInfo.DefaultInstance;
    using var inputOrt = OrtValue.CreateTensorValueFromMemory(cpuMem, src.AsMemory(), inDims);
    using var cpuOutOrt = OrtValue.CreateTensorValueFromMemory(cpuMem, dst.AsMemory(), outDims);

    ioBinding.BindInput(inputName, inputOrt);
    ioBinding.BindOutput(outputName, cpuOutOrt);
    session.RunWithBinding(runOptions, ioBinding);
    ioBinding.SynchronizeBoundOutputs();

    return dst;
}

static void ReportAccuracy(string baselineName, float[] baseline, string candidateName, float[] candidate)
{
    if (baseline.Length != candidate.Length)
    {
        Console.WriteLine($"Accuracy compare skipped: length mismatch ({baseline.Length} vs {candidate.Length})");
        return;
    }

    double sumAbs = 0;
    double sumSq = 0;
    double maxAbs = 0;
    for (var i = 0; i < baseline.Length; i++)
    {
        var diff = Math.Abs((double)candidate[i] - baseline[i]);
        sumAbs += diff;
        sumSq += diff * diff;
        if (diff > maxAbs)
        {
            maxAbs = diff;
        }
    }

    var mae = sumAbs / baseline.Length;
    var rmse = Math.Sqrt(sumSq / baseline.Length);
    var psnr = 20.0 * Math.Log10(1.0 / Math.Max(rmse, 1e-12));
    Console.WriteLine(
        $"ACCURACY ({candidateName} vs {baselineName}): MAE={mae:F6} MaxAbs={maxAbs:F6} RMSE={rmse:F6} PSNR={psnr:F2}dB");
}

static void PrintStats(double[] fill, double[] run, double[] read)
{
    static double Percentile(double[] sorted, double q)
    {
        var idx = (int)Math.Min(sorted.Length - 1, Math.Max(0, Math.Ceiling(sorted.Length * q) - 1));
        return sorted[idx];
    }

    static string Stat(double[] a)
    {
        var s = a.OrderBy(x => x).ToArray();
        var med = s[s.Length / 2];
        var p95 = Percentile(s, 0.95);
        return $"P50={med:F2}ms P95={p95:F2}ms min={s[0]:F2}ms max={s[^1]:F2}ms";
    }

    var total = new double[run.Length];
    for (var i = 0; i < run.Length; i++)
    {
        total[i] = fill[i] + run[i] + read[i];
    }

    Console.WriteLine($"FILL(Pack)   {Stat(fill)}");
    Console.WriteLine($"RUN(infer)   {Stat(run)}");
    Console.WriteLine($"READ(Unpack) {Stat(read)}");
    Console.WriteLine($"TOTAL        {Stat(total)}");
}

static bool TryParseArgs(string[] args, out BenchOptions opts)
{
    var model = DefaultModel;
    string? compare = null;
    var height = 1088;
    var width = 1920;
    var gpuId = 0;
    var warmup = 5;
    var iters = 20;
    var forceCpu = false;
    var useIoBind = true;
    var dmlOut = false;
    var help = false;
    var positional = new List<string>();

    for (var i = 0; i < args.Length; i++)
    {
        var a = args[i];
        switch (a)
        {
            case "-h" or "--help":
                help = true;
                break;
            case "--cpu":
                forceCpu = true;
                break;
            case "--iobind":
                useIoBind = true;
                break;
            case "--no-iobind":
                useIoBind = false;
                break;
            case "--dml-out":
                dmlOut = true;
                break;
            case "--model" when i + 1 < args.Length:
                model = args[++i];
                break;
            case "--compare" or "--accuracy" when i + 1 < args.Length:
                compare = args[++i];
                break;
            case "--height" when i + 1 < args.Length && int.TryParse(args[++i], CultureInfo.InvariantCulture, out var h):
                height = h;
                break;
            case "--width" when i + 1 < args.Length && int.TryParse(args[++i], CultureInfo.InvariantCulture, out var w):
                width = w;
                break;
            case "--gpu" when i + 1 < args.Length && int.TryParse(args[++i], CultureInfo.InvariantCulture, out var g):
                gpuId = g;
                break;
            case "--warmup" when i + 1 < args.Length && int.TryParse(args[++i], CultureInfo.InvariantCulture, out var wu):
                warmup = Math.Max(0, wu);
                break;
            case "--iters" when i + 1 < args.Length && int.TryParse(args[++i], CultureInfo.InvariantCulture, out var it):
                iters = Math.Max(1, it);
                break;
            default:
                if (a.StartsWith("--", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"Unknown or incomplete option: {a}");
                    opts = default!;
                    return false;
                }

                positional.Add(a);
                break;
        }
    }

    if (positional.Count >= 1)
    {
        model = positional[0];
    }

    if (positional.Count >= 2 && int.TryParse(positional[1], CultureInfo.InvariantCulture, out var ph))
    {
        height = ph;
    }

    if (positional.Count >= 3 && int.TryParse(positional[2], CultureInfo.InvariantCulture, out var pw))
    {
        width = pw;
    }

    opts = new BenchOptions(model, compare, height, width, gpuId, warmup, iters, forceCpu, useIoBind, dmlOut, help);
    return true;
}

static void PrintUsage()
{
    Console.WriteLine(
        "Usage: rife-lab [<model.onnx>] [H=1088] [W=1920] [options]\n" +
        "Options:\n" +
        "  --model <path>     ONNX model path\n" +
        "  --compare <path>   Baseline FP32 ONNX model for MAE/MaxAbs/RMSE/PSNR check\n" +
        "  --height <H>       Input height (must be multiple of 16; vf_rife pads 1080->1088)\n" +
        "  --width <W>        Input width (must be multiple of 16)\n" +
        "  --gpu <id>         DirectML adapter index (default: 0)\n" +
        "  --warmup <N>       Warmup iterations (default: 5)\n" +
        "  --iters <N>        Measured iterations (default: 20)\n" +
        "  --iobind           Use OrtIoBinding with pre-allocated buffers (default)\n" +
        "  --dml-out          Bind output to DML device memory (no D2H readback during RUN)\n" +
        "  --no-iobind        Use standard Session.Run\n" +
        "  --cpu              Force CPU ExecutionProvider");
}

sealed record BenchOptions(
    string ModelPath,
    string? CompareModelPath,
    int Height,
    int Width,
    int GpuId,
    int Warmup,
    int Iters,
    bool ForceCpu,
    bool UseIoBind,
    bool DmlOut,
    bool ShowHelp);
