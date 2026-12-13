using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Env-gated survey for #2736: every session of the bake's PSF store with a retained master, asked the one rule
/// (<see cref="Image.ModelInputDivisor"/>) beside the divisor the exporter used before the rule was one (the larger of 1,
/// the master's <c>MaxValue</c> label and its NaN-aware data maximum, written out below for this survey only). One CSV row per
/// session; a row where the two differ is flagged.
/// <para>Set <c>TIANWEN_UNITRULE_BAKE</c> and <c>TIANWEN_UNITRULE_OUT</c> (a CSV path).</para>
/// </summary>
[Collection("Imaging")]
public sealed class UnitRuleStoreSurveyProbe(ITestOutputHelper output)
{
    [Fact]
    public async Task AskEveryRetainedMasterTheUnitRule()
    {
        var bake = Environment.GetEnvironmentVariable("TIANWEN_UNITRULE_BAKE");
        var outPath = Environment.GetEnvironmentVariable("TIANWEN_UNITRULE_OUT");
        Assert.SkipWhen(bake is null || outPath is null, "TIANWEN_UNITRULE_* not set");
        var ct = TestContext.Current.CancellationToken;
        var psfStore = await DatasetPsfStore.ReadAsync(Path.Combine(bake, "stats", DatasetPsfStore.FileName), null, ct);

        var csv = new StringBuilder("session,channels,max_label,data_max,sensor_full_scale_adu,meta_unit_referred,is_unit_referred,divisor,old_divisor,differs\n");
        int rows = 0, differs = 0;
        foreach (var sessionId in psfStore.Keys.Order(StringComparer.Ordinal))
        {
            if (!File.Exists(RetainedMasterStore.PathFor(bake, sessionId)) || !RetainedMasterStore.TryRead(bake, sessionId, out var master))
            {
                continue;
            }
            var dataMax = float.NegativeInfinity;
            for (var c = 0; c < master.ChannelCount; c++)
            {
                var data = master.GetChannel(c).Data;
                foreach (var v in data)
                {
                    if (!float.IsNaN(v) && v > dataMax)
                    {
                        dataMax = v;
                    }
                }
            }
            var label = master.MaxValue;
            var oldDivisor = MathF.Max(1f, MathF.Max(label, dataMax));
            var divisor = master.ModelInputDivisor;
            var differ = Math.Abs(divisor - oldDivisor) > 1e-6f * MathF.Max(divisor, oldDivisor);
            rows++;
            differs += differ ? 1 : 0;
            csv.Append(CultureInfo.InvariantCulture,
                $"\"{sessionId}\",{master.ChannelCount},{label:G9},{dataMax:G9},{master.ImageMeta.SensorFullScaleAdu?.ToString("G9", CultureInfo.InvariantCulture) ?? ""},{(master.ImageMeta.UnitReferred ? 1 : 0)},{(master.IsUnitReferred ? 1 : 0)},{divisor:G9},{oldDivisor:G9},{(differ ? 1 : 0)}\n");
            if (differ)
            {
                output.WriteLine($"DIFFERS {sessionId}: rule {divisor:G9}, before {oldDivisor:G9} (label {label:G9}, data max {dataMax:G9})");
            }
            master.Release();
        }
        await File.WriteAllTextAsync(outPath, csv.ToString(), ct);
        output.WriteLine($"{differs} of {rows} retained masters change divisor");
    }
}
