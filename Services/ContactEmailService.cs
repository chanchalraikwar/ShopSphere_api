using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ShopSphere.Api.DTOs;

namespace ShopSphere.Api.Services;

public class ContactEmailService
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ContactEmailService> _logger;

    public ContactEmailService(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<ContactEmailService> logger)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task SendAsync(
        ContactMessageRequest contact,
        CancellationToken cancellationToken)
    {
        var apiKey = _configuration["Resend:ApiKey"];
        var fromEmail = _configuration["Resend:FromEmail"];
        var fromName = _configuration["Resend:FromName"] ?? "ShopSphere";
        var toEmail = _configuration["Contact:ToEmail"];

        if (string.IsNullOrWhiteSpace(apiKey) ||
            string.IsNullOrWhiteSpace(fromEmail) ||
            string.IsNullOrWhiteSpace(toEmail))
        {
            throw new InvalidOperationException(
                "Resend API key, sender email and support recipient must be configured.");
        }

        var safeName = WebUtility.HtmlEncode(contact.Name.Trim());
        var safeEmail = WebUtility.HtmlEncode(contact.Email.Trim());
        var safeSubject = WebUtility.HtmlEncode(contact.Subject.Trim());
        var safeMessage = WebUtility.HtmlEncode(contact.Message.Trim());

        var emailPayload = new
        {
            from = $"{fromName} <{fromEmail}>",
            to = new[] { toEmail },
            reply_to = contact.Email.Trim(),
            subject = $"ShopSphere Contact: {contact.Subject.Trim()}",
            html = $"""
                <!DOCTYPE html>
                <html>
                <body style="font-family:Arial,sans-serif;color:#1e293b;">
                    <h2>New ShopSphere Contact Message</h2>

                    <p><strong>Name:</strong> {safeName}</p>
                    <p><strong>Email:</strong> {safeEmail}</p>
                    <p><strong>Subject:</strong> {safeSubject}</p>

                    <hr />

                    <h3>Message</h3>
                    <p style="white-space:pre-wrap;">{safeMessage}</p>

                    <hr />
                    <p style="color:#64748b;font-size:12px;">
                        Sent using the ShopSphere Contact Us form.
                    </p>
                </body>
                </html>
                """,
            text = $"""
                New ShopSphere Contact Message

                Name: {contact.Name}
                Email: {contact.Email}
                Subject: {contact.Subject}

                Message:
                {contact.Message}
                """
        };

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "emails");

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", apiKey);

        request.Content = JsonContent.Create(emailPayload);

        using var response = await _httpClient.SendAsync(
            request,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(
                cancellationToken);

            _logger.LogError(
                "Resend API rejected contact email. StatusCode={StatusCode}, Response={Response}",
                (int)response.StatusCode,
                errorBody);

            throw new HttpRequestException(
                "The email provider could not accept the contact message.",
                null,
                response.StatusCode);
        }

        _logger.LogInformation(
            "Contact email accepted by Resend for support inbox {Recipient}.",
            toEmail);
    }
}