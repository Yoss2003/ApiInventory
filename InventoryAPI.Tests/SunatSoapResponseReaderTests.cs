using System.Xml.Linq;
using InventoryAPI.Services;
namespace InventoryAPI.Tests;
public sealed class SunatSoapResponseReaderTests
{
    [Theory]
    [InlineData("applicationResponse")]
    [InlineData("document")]
    public void ReadValue_ExtractsCdrFromSupportedSendBillResponseField(string fieldName)
    {
        XNamespace soap="http://schemas.xmlsoap.org/soap/envelope/";
        XNamespace service="http://service.sunat.gob.pe";
        var envelope=new XDocument(new XElement(soap+"Envelope",
            new XElement(soap+"Header"),new XElement(soap+"Body",
                new XElement(service+"sendBillResponse",new XElement(fieldName,"UEsDBA==")))));
        Assert.Equal("UEsDBA==",SunatSoapResponseReader.ReadValue(envelope,"applicationResponse","document"));
    }
    [Fact]
    public void ReadValue_DoesNotReadMatchingFieldOutsideSoapBody()
    {
        XNamespace soap="http://schemas.xmlsoap.org/soap/envelope/";
        var envelope=new XDocument(new XElement(soap+"Envelope",
            new XElement(soap+"Header",new XElement("document","not-a-cdr")),
            new XElement(soap+"Body",new XElement("sendBillResponse"))));
        Assert.Null(SunatSoapResponseReader.ReadValue(envelope,"document","applicationResponse"));
    }
    [Fact]
    public void ReadValue_ReturnsNullForSoapFault()
    {
        XNamespace soap="http://schemas.xmlsoap.org/soap/envelope/";
        var envelope=new XDocument(new XElement(soap+"Envelope",
            new XElement(soap+"Body",new XElement(soap+"Fault",
                new XElement("faultcode","soap:Client.1037"),new XElement("faultstring","Rejected")))));
        Assert.Null(SunatSoapResponseReader.ReadValue(envelope,"document","applicationResponse"));
        Assert.NotNull(SunatSoapResponseReader.FindFault(envelope));
    }
    [Fact]
    public void GetBodyElementNames_ExcludesResponsePayload()
    {
        XNamespace soap="http://schemas.xmlsoap.org/soap/envelope/";
        XNamespace service="http://service.sunat.gob.pe";
        var envelope=new XDocument(new XElement(soap+"Envelope",
            new XElement(soap+"Body",new XElement(service+"sendBillResponse",
                new XElement("applicationResponse","SENSITIVE_BASE64")))));
        Assert.Equal(new[]{"sendBillResponse"},SunatSoapResponseReader.GetBodyElementNames(envelope));
    }
}