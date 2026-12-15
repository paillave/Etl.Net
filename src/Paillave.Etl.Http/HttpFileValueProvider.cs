using System;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Fluid;
using Paillave.Etl.Core;

namespace Paillave.Etl.Http;

public class HttpFileValueProvider(
    string code,
    string name,
    string connectionName,
    HttpAdapterConnectionParameters connectionParameters,
    HttpAdapterProviderParameters providerParameters
    )
        : FileValueProviderBase<HttpAdapterConnectionParameters, HttpAdapterProviderParameters>(code, name, connectionName, connectionParameters, providerParameters)
{
    public override ProcessImpact PerformanceImpact => ProcessImpact.Heavy;
    public override ProcessImpact MemoryFootPrint => ProcessImpact.Average;

    public override IFileValue Provide(JsonNode? fileSpecific)
    {
        return new HttpFileValue(
                JsonSerializer.Deserialize<FileSpecialData>(fileSpecific)!.Url,
                connectionParameters,
                providerParameters);
    }

    protected override void Provide(object input,
        Action<IFileValue, FileReference> pushFileValue,
        HttpAdapterConnectionParameters connectionParameters,
        HttpAdapterProviderParameters providerParameters,
        CancellationToken cancellationToken
    )
    {
        var url = HttpFileValueProvider.FluidMergeAsync(connectionParameters.Url, input);
        var fileValue = new HttpFileValue(
                url,
                connectionParameters,
                providerParameters
            );
        var fileReference = new FileReference(fileValue.Name, this.Code, JsonSerializer.SerializeToNode(new FileSpecialData { Url = url }));
        pushFileValue(fileValue, fileReference);
    }
    private static string FluidMergeAsync(string template, object? data)
    {
        // A URL without Liquid markup is used as is: no parsing, no rendering.
        if (string.IsNullOrEmpty(template) || (!template.Contains("{{") && !template.Contains("{%")))
            return template;
        var parser = new FluidParser();
        // Fluid 3: TemplateOptions is immutable and built with TemplateOptionsBuilder.
        var context = new TemplateContext(data ?? new(), new TemplateOptionsBuilder()
            .WithModelNamesComparer(StringComparer.InvariantCultureIgnoreCase)
            .Build());
        if (parser.TryParse(template, out var fTemplate, out var error))
        {
            return fTemplate.Render(context);
        }
        else
        {
            throw new Exception($"Error: {error}");
        }
    }

    protected override void Test(
        HttpAdapterConnectionParameters connectionParameters,
        HttpAdapterProviderParameters providerParameters)
    {
        using var httpClient = new HttpClient();
        HttpHelpers.GetResponse(connectionParameters, providerParameters, httpClient).Wait();
    }

    private class FileSpecialData
    {
        public required string Url { get; set; }
    }
}
