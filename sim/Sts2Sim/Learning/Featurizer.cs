using System.Text;
using System.Text.Json;

namespace Sts2Sim.Learning;

/// <summary>
/// Single source of truth for turning an encoded decision (see <see cref="Encoder"/>) into fixed-shape tensors.
/// Used both to build training arrays (.npy) and at inference time (ONNX), so training and play can't drift apart.
/// Index conventions: 0 = padding for id tensors; "none" slots for candidate hand/unit/potion indices are MaxHand/MaxUnits/MaxPotions.
/// </summary>
public static class Featurizer
{
    public const int G = 19, Relics = 32, Potions = 5, Hand = Encoder.MaxHand, HandF = 5, Bags = 3, BagSize = 48,
        Units = Encoder.MaxUnits, UnitF = 8, Intents = 15, UnitPowers = 16, SelOpts = 24, Cands = 64;

    /// <summary>Tensor name -> (shape per sample, isInt).</summary>
    public static readonly (string name, int[] shape, bool isInt)[] Spec =
    [
        ("g", [G], false), ("ch", [1], true), ("relics", [Relics], true), ("potions", [Potions], true),
        ("hand_c", [Hand], true), ("hand_t", [Hand], true), ("hand_f", [Hand, HandF], false),
        ("bag_c", [Bags, BagSize], true), ("bag_n", [Bags, BagSize], false),
        ("unit_m", [Units], true), ("unit_f", [Units, UnitF], false), ("unit_ib", [Units, Intents], false),
        ("unit_pc", [Units, UnitPowers], true), ("unit_pa", [Units, UnitPowers], false), ("unit_mask", [Units], false),
        ("sel_o", [SelOpts], true), ("sel_f", [3], false),
        ("cand_t", [Cands], true), ("cand_h", [Cands], true), ("cand_u", [Cands], true), ("cand_p", [Cands], true),
        ("cand_ch", [Cands, SelOpts], false), ("cand_mask", [Cands], false),
    ];

    public sealed class Sample
    {
        public readonly Dictionary<string, float[]> F = new();
        public readonly Dictionary<string, long[]> I = new();
        public Sample()
        {
            foreach (var (name, shape, isInt) in Spec)
            {
                int n = shape.Aggregate(1, (a, b) => a * b);
                if (isInt) I[name] = new long[n]; else F[name] = new float[n];
            }
        }
    }

    /// <summary>Some creatures have effectively infinite HP (e.g. 10^9 dummies); keep scaled features bounded.</summary>
    static float Clip(double x) => (float)Math.Clamp(x, -10, 10);

    static float Log(double x) => (float)(Math.Sign(x) * Math.Log(1 + Math.Abs(x)));

    static readonly double[] GScale = [100, 100, 50, 5, 5, 10, 20, 1, 1, 1, 3, 10, 30, 30, 30, 10, 50, 5, 5];

    /// <summary>Featurize one encoded state (the "s" object written by <see cref="Encoder.WriteState"/>). Returns false if it doesn't fit.</summary>
    public static bool Fill(JsonElement s, Sample x)
    {
        var g = s.GetProperty("g");
        int gi = 0;
        foreach (var v in g.EnumerateArray()) { if (gi < G) x.F["g"][gi] = Clip(v.GetDouble() / GScale[gi]); gi++; }
        x.I["ch"][0] = s.GetProperty("ch").GetInt32();
        FillIds(s.GetProperty("relics"), x.I["relics"]);
        FillIds(s.GetProperty("potions"), x.I["potions"]);

        int h = 0;
        foreach (var c in s.GetProperty("hand").EnumerateArray())
        {
            if (h >= Hand) break;
            var a = c.EnumerateArray().Select(e => e.GetDouble()).ToArray(); // card, upg, cost, costsX, playable, type
            x.I["hand_c"][h] = (long)a[0];
            x.I["hand_t"][h] = (long)a[5] + 1;
            var f = x.F["hand_f"];
            f[h * HandF + 0] = (float)a[1]; f[h * HandF + 1] = (float)(a[2] / 3.0); f[h * HandF + 2] = (float)a[3];
            f[h * HandF + 3] = (float)a[4]; f[h * HandF + 4] = 1;
            h++;
        }

        string[] bags = ["draw", "disc", "exh"];
        for (int b = 0; b < Bags; b++)
        {
            int k = 0;
            foreach (var e in s.GetProperty(bags[b]).EnumerateArray())
            {
                if (k >= BagSize) break;
                x.I["bag_c"][b * BagSize + k] = e[0].GetInt32();
                x.F["bag_n"][b * BagSize + k] = Log(e[1].GetInt32());
                k++;
            }
        }

        int u = 0;
        foreach (var e in s.GetProperty("units").EnumerateArray())
        {
            if (u >= Units) break;
            x.I["unit_m"][u] = e.GetProperty("m").GetInt32();
            var uf = e.GetProperty("f").EnumerateArray().Select(v => v.GetDouble()).ToArray(); // isPlayer,isEnemy,alive,hp,maxHp,block,dmg,hits
            double[] sc = [1, 1, 1, 100, 100, 50, 50, 5];
            for (int i = 0; i < UnitF; i++) x.F["unit_f"][u * UnitF + i] = Clip(uf[i] / sc[i]);
            int bits = e.GetProperty("ib").GetInt32();
            for (int i = 0; i < Intents; i++) x.F["unit_ib"][u * Intents + i] = (bits >> i & 1) != 0 ? 1 : 0;
            int p = 0;
            foreach (var pw in e.GetProperty("p").EnumerateArray())
            {
                if (p >= UnitPowers) break;
                x.I["unit_pc"][u * UnitPowers + p] = pw[0].GetInt32();
                x.F["unit_pa"][u * UnitPowers + p] = Log(pw[1].GetDouble());
                p++;
            }
            x.F["unit_mask"][u] = 1;
            u++;
        }

        if (s.TryGetProperty("sel", out var sel))
        {
            FillIds(sel.GetProperty("opts"), x.I["sel_o"]);
            x.F["sel_f"][0] = 1; x.F["sel_f"][1] = sel.GetProperty("min").GetInt32() / 5f; x.F["sel_f"][2] = sel.GetProperty("max").GetInt32() / 5f;
        }

        int ci = 0;
        foreach (var c in s.GetProperty("cands").EnumerateArray())
        {
            if (ci >= Cands) return false;
            var a = c.EnumerateArray().Select(e => e.GetInt32()).ToArray(); // type, hand, unit, potionSlot, [chosen opts...]
            x.I["cand_t"][ci] = a[0] + 1;
            x.I["cand_h"][ci] = a[1] is >= 0 and < Hand ? a[1] : Hand;
            x.I["cand_u"][ci] = a[2] is >= 0 and < Units ? a[2] : Units;
            x.I["cand_p"][ci] = a[3] is >= 0 and < Potions ? a[3] : Potions;
            for (int j = 4; j < a.Length; j++) if (a[j] < SelOpts) x.F["cand_ch"][ci * SelOpts + a[j]] = 1;
            x.F["cand_mask"][ci] = 1;
            ci++;
        }
        return ci > 0;
    }

    static void FillIds(JsonElement arr, long[] dst)
    {
        int i = 0;
        foreach (var e in arr.EnumerateArray()) { if (i >= dst.Length) break; dst[i++] = e.GetInt32(); }
    }

    /// <summary>Convert generated jsonl.gz decision files into one .npy per tensor (+ labels) for training.</summary>
    public static void ConvertToNpy(IEnumerable<string> inputs, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var cols = Spec.ToDictionary(sp => sp.name, sp => (sp.isInt ? (object)new List<long[]>() : new List<float[]>()));
        var label = new List<long>(); var won = new List<float>(); var lp = new List<float>();
        var pi = new List<float[]>(); var rstep = new List<float>(); var hpFrac = new List<float>(); var split = new List<long>();
        var combat = new List<long>(); var step = new List<long>(); var combatIds = new Dictionary<string, int>();
        int skipped = 0;
        foreach (var path in inputs)
        {
            using var gz = new System.IO.Compression.GZipStream(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), System.IO.Compression.CompressionMode.Decompress);
            using var rd = new StreamReader(gz);
            // files still being written (or cut off) end mid-stream: keep every complete line before that point
            string? NextLine()
            {
                try { return rd.ReadLine(); }
                catch (Exception e) when (e is InvalidDataException or IOException) { Console.Error.WriteLine($"[featurize] {Path.GetFileName(path)}: truncated, kept earlier lines"); return null; }
            }
            for (string? line; (line = NextLine()) != null;)
            {
                if (line.Length == 0 || line[0] != '{') continue;
                JsonDocument? probe = null;
                try { probe = JsonDocument.Parse(line.EndsWith("}}") ? line : line + "}"); } catch (JsonException) { break; } // partial last line
                probe.Dispose();
                // generator v1 omitted the final closing brace of each line; accept both
                if (!line.EndsWith("}}")) line += "}";
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                var x = new Sample();
                int a = r.GetProperty("a").GetInt32();
                if (a >= Cands || !Fill(r.GetProperty("s"), x)) { skipped++; continue; }
                foreach (var (name, _, isInt) in Spec)
                    if (isInt) ((List<long[]>)cols[name]).Add(x.I[name]); else ((List<float[]>)cols[name]).Add(x.F[name]);
                label.Add(a);
                lp.Add(r.TryGetProperty("lp", out var lpe) ? (float)lpe.GetDouble() : 0f);
                var piv = new float[Cands];
                if (r.TryGetProperty("pi", out var pie)) { int j = 0; foreach (var e in pie.EnumerateArray()) { if (j < Cands) piv[j] = (float)e.GetDouble(); j++; } }
                else piv[a] = 1;
                pi.Add(piv);
                rstep.Add(r.TryGetProperty("r", out var re) ? (float)re.GetDouble() : 0f);
                won.Add(r.GetProperty("won").GetInt32());
                hpFrac.Add(r.GetProperty("hpEnd").GetInt32() / (float)Math.Max(1, r.GetProperty("maxHp").GetInt32()));
                split.Add(r.GetProperty("split").GetString() == "test" ? 1 : 0);
                string cid = r.GetProperty("cid").GetString()!;
                if (!combatIds.TryGetValue(cid, out int ci)) combatIds[cid] = ci = combatIds.Count;
                combat.Add(ci);
                step.Add(r.GetProperty("t").GetInt32());
            }
        }
        int n = label.Count;
        foreach (var (name, shape, isInt) in Spec)
        {
            int[] full = [n, .. shape];
            if (isInt) Npy.Write(Path.Combine(outDir, name + ".npy"), ((List<long[]>)cols[name]).SelectMany(v => v).ToArray(), full);
            else Npy.Write(Path.Combine(outDir, name + ".npy"), ((List<float[]>)cols[name]).SelectMany(v => v).ToArray(), full);
        }
        Npy.Write(Path.Combine(outDir, "label.npy"), label.ToArray(), [n]);
        Npy.Write(Path.Combine(outDir, "won.npy"), won.ToArray(), [n]);
        Npy.Write(Path.Combine(outDir, "lp.npy"), lp.ToArray(), [n]);
        Npy.Write(Path.Combine(outDir, "pi.npy"), pi.SelectMany(v => v).ToArray(), [n, Cands]);
        Npy.Write(Path.Combine(outDir, "rstep.npy"), rstep.ToArray(), [n]);
        Npy.Write(Path.Combine(outDir, "hpfrac.npy"), hpFrac.ToArray(), [n]);
        Npy.Write(Path.Combine(outDir, "split.npy"), split.ToArray(), [n]);
        Npy.Write(Path.Combine(outDir, "combat.npy"), combat.ToArray(), [n]);
        Npy.Write(Path.Combine(outDir, "step.npy"), step.ToArray(), [n]);
        File.WriteAllText(Path.Combine(outDir, "meta.json"), JsonSerializer.Serialize(new
        {
            samples = n, skipped, combats = combatIds.Count,
            spec = Spec.Select(sp => new { sp.name, sp.shape, sp.isInt }),
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"[featurize] {n} samples ({skipped} skipped) from {combatIds.Count} combats -> {outDir}");
    }
}

/// <summary>Minimal .npy (v1.0) writer for little-endian float32 / int64 arrays.</summary>
public static class Npy
{
    public static void Write(string path, float[] data, int[] shape) => Write(path, "<f4", shape, w => { foreach (var v in data) w.Write(v); });
    public static void Write(string path, long[] data, int[] shape) => Write(path, "<i8", shape, w => { foreach (var v in data) w.Write(v); });

    static void Write(string path, string descr, int[] shape, Action<BinaryWriter> body)
    {
        string shp = shape.Length == 1 ? $"({shape[0]},)" : "(" + string.Join(", ", shape) + ")";
        string header = $"{{'descr': '{descr}', 'fortran_order': False, 'shape': {shp}, }}";
        int total = 10 + header.Length + 1;
        header += new string(' ', (64 - total % 64) % 64) + "\n";
        using var w = new BinaryWriter(File.Create(path));
        w.Write((byte)0x93); w.Write(Encoding.ASCII.GetBytes("NUMPY")); w.Write((byte)1); w.Write((byte)0);
        w.Write((ushort)header.Length); w.Write(Encoding.ASCII.GetBytes(header));
        body(w);
    }
}
