using CloudOrc.TallyConnector.Documents;
using CloudOrc.TallyConnector.Domain;
using CloudOrc.TallyConnector.Registration;

namespace CloudOrc.TallyConnector.Tests;

public class PhoneNormalizerTests
{
    [Theory]
    [InlineData("9876543210", "+919876543210")]
    [InlineData("98765 43210", "+919876543210")]
    [InlineData("98765-43210", "+919876543210")]
    [InlineData("098765 43210", "+919876543210")]
    [InlineData("+91 98765 43210", "+919876543210")]
    [InlineData("+91-98765-43210", "+919876543210")]
    [InlineData("919876543210", "+919876543210")]
    [InlineData("0091 98765 43210", "+919876543210")]
    [InlineData("(98765) 43210", "+919876543210")]
    [InlineData("98765 43210, 98111 22222", "+919876543210")]
    [InlineData("+1 415 555 2671", "+14155552671")]
    [InlineData("+44 7911 123456", "+447911123456")]
    public void Valid_numbers_become_e164(string raw, string expected) =>
        Assert.Equal(expected, PhoneNormalizer.ToE164(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("12345")]
    [InlineData("022-2345678")]     // landline, too short
    [InlineData("1123456789")]      // 10 digits but not an Indian mobile (starts 1)
    [InlineData("98765432101234")]  // too long without +
    [InlineData("call 9876543210")] // letters
    [InlineData("+91 12345 67890")] // +91 but not a mobile
    [InlineData("+12")]             // too short
    public void Invalid_numbers_become_null(string? raw) =>
        Assert.Null(PhoneNormalizer.ToE164(raw));

    [Fact]
    public void Default_country_code_is_configurable() =>
        Assert.Equal("+9715012345678", PhoneNormalizer.ToE164("5012345678", "971"));

    [Fact]
    public void Mask_keeps_only_last_two_digits()
    {
        Assert.Equal("***********10", PhoneMask.Mask("+919876543210"));
        Assert.Equal("(none)", PhoneMask.Mask(null));
    }
}

public class IdempotencyAndEventTypeTests
{
    [Fact]
    public void Idempotency_key_format()
    {
        Assert.Equal(
            "tally:conn-1:c0ffee00-1111:a1b2-0101:tally.sales_invoice.created.v1",
            IdempotencyKey.For("conn-1", "c0ffee00-1111", "a1b2-0101", EventTypes.SalesInvoiceCreated));
    }

    [Theory]
    [InlineData("Sales", null, EventTypes.SalesInvoiceCreated)]
    [InlineData("Receipt", null, EventTypes.ReceiptRecorded)]
    [InlineData("Sales Order", null, EventTypes.SalesOrderCreated)]
    [InlineData("Delivery Note", null, EventTypes.DeliveryNoteCreated)]
    [InlineData("Credit Note", null, EventTypes.CreditNoteCreated)]
    [InlineData("Sales GST", "Sales", EventTypes.SalesInvoiceCreated)]
    [InlineData("sales", null, EventTypes.SalesInvoiceCreated)]
    [InlineData("Purchase", "Purchase", null)]
    [InlineData("Journal", null, null)]
    public void Voucher_types_map_to_event_types(string type, string? parent, string? expected) =>
        Assert.Equal(expected, EventTypes.ForVoucher(type, parent));

    [Theory]
    [InlineData("WATC-AB12-CD34", "WATC-AB12-CD34")]
    [InlineData(" watc-ab12-cd34 ", "WATC-AB12-CD34")]
    [InlineData("WATC-AB12", null)]
    [InlineData("XXXX-AB12-CD34", null)]
    [InlineData("WATC-AB12-CD3$", null)]
    public void Activation_code_format(string code, string? expected) =>
        Assert.Equal(expected, ActivationService.NormalizeCode(code));

    [Theory]
    [InlineData("INV-1048", "INV-1048", true)]
    [InlineData("Invoice INV-1048 Acme", "INV-1048", true)]
    [InlineData("INV-10480", "INV-1048", false)]
    [InlineData("XINV-1048", "INV-1048", false)]
    [InlineData("Sales1048", "1048", true)]
    [InlineData("21048", "1048", false)]
    public void Pdf_name_matching_respects_token_boundaries(string fileName, string voucherNumber, bool expected) =>
        Assert.Equal(expected, PdfLocator.ContainsToken(fileName, voucherNumber));
}
