using DescagaCompronanteSRI.Services.ReceivedDocuments;

namespace DescagaCompronanteSRI.Tests.ReceivedDocuments;

public class XmlExtractionTests
{
    [Fact]
    public void ExtractXml_ReturnsCDataPayload()
    {
        const string xml = "<factura id=\"comprobante\" version=\"1.0.0\"></factura>";
        var result = XmlDocumentDownloadStrategy.ExtractXml($"<partial-response><comprobante><![CDATA[{xml}]]></comprobante></partial-response>");
        Assert.True(result.IsSuccess);
        Assert.Equal(xml, result.Value);
    }

    [Theory]
    [InlineData("<html>Portal error</html>")]
    [InlineData("<!DOCTYPE factura><factura/>")]
    [InlineData("not XML")]
    [InlineData("")]
    public void ExtractXml_RejectsPortalHtmlAndUnsafeContent(string response) =>
        Assert.False(XmlDocumentDownloadStrategy.ExtractXml(response).IsSuccess);
}
