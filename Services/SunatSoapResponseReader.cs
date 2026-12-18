using System.Xml.Linq;
namespace InventoryAPI.Services;
/// <summary>Reads values only from the SOAP Body operation response.</summary>
public static class SunatSoapResponseReader
{
    public static string? ReadValue(XDocument envelope, params string[] localNames)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (localNames is null || localNames.Length == 0)
            throw new ArgumentException("At least one SOAP response field name is required.", nameof(localNames));
        var body = envelope.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Body");
        var operationResponse = body?.Elements().FirstOrDefault();
        if (operationResponse is null || operationResponse.Name.LocalName == "Fault") return null;
        var names = new HashSet<string>(localNames, StringComparer.OrdinalIgnoreCase);
        return operationResponse.DescendantsAndSelf()
            .FirstOrDefault(e => names.Contains(e.Name.LocalName))?.Value.Trim();
    }
    public static XElement? FindFault(XDocument envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var body = envelope.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Body");
        return body?.Elements().FirstOrDefault(e => e.Name.LocalName == "Fault");
    }
    public static IReadOnlyList<string> GetBodyElementNames(XDocument envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var body = envelope.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Body");
        return body?.Elements().Select(e => e.Name.LocalName).ToArray() ?? Array.Empty<string>();
    }
}