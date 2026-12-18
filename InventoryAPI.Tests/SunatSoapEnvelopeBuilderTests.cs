using System.Xml.Linq;
using InventoryAPI.Services;

namespace InventoryAPI.Tests;

public sealed class SunatSoapEnvelopeBuilderTests
{
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Service = "http://service.sunat.gob.pe";
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";

    [Fact]
    public void Build_UsesQualifiedOperationAndUnqualifiedParameters()
    {
        var envelope = SunatSoapEnvelopeBuilder.Build(
            "sendBill",
            "20123456789MODDATOS",
            "MODDATOS",
            new Dictionary<string, string>
            {
                ["fileName"] = "20123456789-01-F001-3.ZIP",
                ["contentFile"] = "c2FtcGxl"
            });

        var operation = envelope.Root!
            .Element(Soap + "Body")!
            .Elements().Single();

        Assert.Equal(Service + "sendBill", operation.Name);
        Assert.Equal("20123456789-01-F001-3.ZIP", operation.Element("fileName")!.Value);
        Assert.Equal("c2FtcGxl", operation.Element("contentFile")!.Value);
        Assert.All(operation.Elements(), parameter => Assert.Equal(XNamespace.None, parameter.Name.Namespace));
    }

    [Fact]
    public void Build_UsesDocumentedWsSecurityUsernameToken()
    {
        var envelope = SunatSoapEnvelopeBuilder.Build(
            "getStatus",
            "20123456789MODDATOS",
            "MODDATOS",
            new Dictionary<string, string> { ["ticket"] = "12345" });

        var token = envelope.Root!
            .Element(Soap + "Header")!
            .Element(Wsse + "Security")!
            .Element(Wsse + "UsernameToken")!;

        Assert.Equal("20123456789MODDATOS", token.Element(Wsse + "Username")!.Value);
        Assert.Equal("MODDATOS", token.Element(Wsse + "Password")!.Value);
        Assert.Equal("12345", envelope.Descendants("ticket").Single().Value);
    }
}
