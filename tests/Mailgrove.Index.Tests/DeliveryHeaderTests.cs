using System.Text;
using Mailgrove.Contracts;

namespace Mailgrove.Index.Tests;

/// <summary>Which addresses an email was delivered to, by its headers. They say nothing about its content.</summary>
public sealed class DeliveryHeaderTests
{
    private static ContentPrint Print(string headers) => new MessageParser().Print(new MemoryStream(Encoding.Latin1.GetBytes(
        headers + "From: anna@example.com\r\nTo: list@example.com\r\nSubject: Offer\r\nDate: Fri, 01 Mar 2024 10:00:00 +0000\r\nMessage-ID: <m1@example.com>\r\n\r\nText\r\n")), MessageFormat.Eml);

    [Theory]
    [InlineData("", "")]
    [InlineData("Delivered-To: info@example.com\r\n", "info@example.com")]
    [InlineData("DELIVERED-TO: <info@example.com>\r\n", "info@example.com")]
    [InlineData("X-Original-To: Info Desk\r\n\t<info@example.com>\r\n", "info@example.com")]
    [InlineData("X-Original-To: \"Desk, Info\" <info@example.com>\r\n", "info@example.com")]
    [InlineData("X-Envelope-To: a@example.com, b@example.com\r\n", "a@example.com|b@example.com")]
    [InlineData("X-Envelope-To: a@example.com\r\nX-Original-To: b@example.com\r\nDelivered-To: A@example.com\r\n", "a@example.com|b@example.com")]
    [InlineData("Delivered-To: a@example.com\r\nDelivered-To: b@example.com\r\n", "a@example.com|b@example.com")]
    [InlineData("Delivered-To:\r\n", "")]
    [InlineData("Delivered-To: \t \r\n", "")]
    [InlineData("Delivered-To: 1-info@example.com\r\n", "1-info@example.com")]
    // No address that is clear: kept as it is written.
    [InlineData("Delivered-To: mailbox\r\n", "mailbox")]
    [InlineData("Delivered-To: info@example.com other@example.com\r\n", "info@example.com other@example.com")]
    [InlineData("Delivered-To: <info@example.com\r\n", "<info@example.com")]
    [InlineData("Delivered-To: a\u0001b\r\n", "a b")]
    [InlineData("X-Delivered-To: info@example.com\r\nDelivered: info@example.com\r\nEnvelope-To: info@example.com\r\n", "")]
    public void The_addresses_of_the_delivery(string headers, string expected)
    {
        var print = Print(headers);
        Assert.Equal(expected, string.Join('|', print.DeliveredTo));
        Assert.True(print.IsSameAs(Print("")));
    }

    [Fact]
    public void A_nuisance_does_not_fill_the_journal()
    {
        var print = Print(string.Concat(Enumerable.Range(0, 5000).Select(i => $"Delivered-To: a{i}@example.com\r\n")));
        Assert.Equal(100, print.DeliveredTo.Count);
        Assert.Equal(500, Assert.Single(Print("Delivered-To: " + new string('x', 20_000) + "\r\n").DeliveredTo).Length);
    }

    /// <summary>The limit never leaves half of a character behind.</summary>
    [Theory]
    [InlineData(498, 500)]
    [InlineData(499, 499)]
    [InlineData(500, 500)]
    public void A_long_value_is_not_cut_inside_a_character(int before, int length)
    {
        var kept = Assert.Single(MsgPrintTests.ParsedWithHeaders("Delivered-To: " + new string('x', before) + "\U0001F600\U0001F600\r\n").DeliveredTo);
        Assert.Equal(length, kept.Length);
        Assert.Equal(kept, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(kept)));
    }

    /// <summary>Only of the email itself, not of one that is attached to it.</summary>
    [Fact]
    public void An_attached_email_was_delivered_to_somebody_else()
    {
        var raw = "Delivered-To: info@example.com\r\nFrom: anna@example.com\r\nDate: Fri, 01 Mar 2024 10:00:00 +0000\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nContent-Type: message/rfc822\r\n\r\n" +
                  "Delivered-To: other@example.com\r\nFrom: bert@example.com\r\nDate: Fri, 01 Mar 2024 10:00:00 +0000\r\n\r\nText\r\n--b--\r\n";
        Assert.Equal(["info@example.com"], new MessageParser().Print(new MemoryStream(Encoding.ASCII.GetBytes(raw)), MessageFormat.Eml).DeliveredTo);
    }
}
