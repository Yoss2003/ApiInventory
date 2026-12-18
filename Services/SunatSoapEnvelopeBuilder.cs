using System.Xml.Linq;

namespace InventoryAPI.Services;

/// <summary>
/// Builds SOAP 1.1 requests using SUNAT's documented message shape.
/// The operation element is qualified with the service namespace, while
/// its parameters are unqualified child elements.
/// </summary>
public static class SunatSoapEnvelopeBuilder
{
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Service = "http://service.sunat.gob.pe";
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";

    public static XDocument Build(
        string method,
        string username,
        string password,
        IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(parameters);

        if (parameters.Count == 0 || parameters.Any(parameter =>
            string.IsNullOrWhiteSpace(parameter.Key) ||
            parameter.Key.Contains(':', StringComparison.Ordinal) ||
            parameter.Key.Contains(' ', StringComparison.Ordinal)))
            throw new ArgumentException("Los parámetros SOAP de SUNAT no son válidos.", nameof(parameters));

        return new XDocument(new XElement(Soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "ser", Service),
            new XAttribute(XNamespace.Xmlns + "wsse", Wsse),
            new XElement(Soap + "Header",
                new XElement(Wsse + "Security",
                    new XElement(Wsse + "UsernameToken",
                        new XElement(Wsse + "Username", username),
                        new XElement(Wsse + "Password", password)))),
            new XElement(Soap + "Body",
                new XElement(Service + method,
                    parameters.Select(parameter => new XElement(XName.Get(parameter.Key), parameter.Value))))));
    }
}
