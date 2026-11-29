using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.Lib.Tests;

/// <summary>What <see cref="PlainOperation"/> takes: nothing, so its panel has no settings to show.</summary>
internal sealed record PlainSettings;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PlainSettings))]
internal sealed partial class PlainJsonContext : JsonSerializerContext;

/// <summary>A stored operation with no settings that copies its input: the step whose panel says it has nothing to change.</summary>
internal sealed class PlainOperation : Operation<PlainSettings>
{
    public override OperationDescription Description { get; } = new(
        "plain", Version: 1, Title: "Plain", Verb: "none", OperationOutputKind.Stored, ExtraInputs: [], Settings: [])
    {
        Summary = "Copies the image and has nothing to set.",
    };

    protected override JsonTypeInfo<PlainSettings> SettingsInfo => PlainJsonContext.Default.PlainSettings;

    public override ImmutableArray<string> CommandLine(PlainSettings settings, IReadOnlyList<string> inputs, string output)
        => [Description.Id, inputs[0], "-o", output];

    public override ValueTask<OperationOutcome> RunAsync(PlainSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (!inputs[0].TryRead(out var image, out var wcs, out var refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        OperationOutput.Write(image, outputPath, wcs);
        return ValueTask.FromResult(OperationOutcome.Done);
    }
}
