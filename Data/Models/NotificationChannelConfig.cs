/* In the name of God, the Merciful, the Compassionate */

using System.Text.Json.Serialization;

namespace SQLTriage.Data.Models
{
    /// <summary>
    /// Root configuration for all outbound notification channels.
    /// Persisted to Config/notification-channels.json.
    ///
    /// <para>Every secret in this tree carries <see cref="StoredSecretAttribute"/>: sealed at every save by
    /// <see cref="StoredSecretSealer"/> and at the first load. A new string property here is classified by
    /// StoredSecretCensusTests (marked, or in its not-secret table with a reason) or that census goes red.</para>
    /// </summary>
    public class NotificationChannelConfig
    {
        [JsonPropertyName("smtp")]
        public SmtpChannelConfig Smtp { get; set; } = new();

        [JsonPropertyName("teamsWebhook")]
        public TeamsWebhookChannelConfig TeamsWebhook { get; set; } = new();

        [JsonPropertyName("slack")]
        public SlackChannelConfig Slack { get; set; } = new();

        [JsonPropertyName("webhook")]
        public WebhookChannelConfig Webhook { get; set; } = new();

        [JsonPropertyName("pagerDuty")]
        public PagerDutyChannelConfig PagerDuty { get; set; } = new();

        [JsonPropertyName("serviceNow")]
        public ServiceNowChannelConfig ServiceNow { get; set; } = new();

        [JsonPropertyName("whatsApp")]
        public WhatsAppChannelConfig WhatsApp { get; set; } = new();

        [JsonPropertyName("alertWindows")]
        public AlertWindowConfig AlertWindows { get; set; } = new();

        [JsonPropertyName("lastModified")]
        public DateTime? LastModified { get; set; }
    }

    public class SmtpChannelConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("port")]
        public int Port { get; set; } = 587;

        [JsonPropertyName("useTls")]
        public bool UseTls { get; set; } = true;

        [JsonPropertyName("username")]
        public string Username { get; set; } = string.Empty;

        /// <summary>
        /// Encrypted via CredentialProtector. Never stored in plaintext.
        /// </summary>
        [StoredSecret]
        [JsonPropertyName("password")]
        public string Password { get; set; } = string.Empty;

        [JsonPropertyName("fromAddress")]
        public string FromAddress { get; set; } = string.Empty;

        [JsonPropertyName("fromName")]
        public string FromName { get; set; } = "SQLTriage";

        [JsonPropertyName("replyToAddress")]
        public string ReplyToAddress { get; set; } = string.Empty;

        [JsonPropertyName("toAddresses")]
        public List<string> ToAddresses { get; set; } = new();

        /// <summary>
        /// Minimum severity to send email: info, warning, critical
        /// </summary>
        [JsonPropertyName("minimumSeverity")]
        public string MinimumSeverity { get; set; } = "warning";

        // ── OAuth2 / Microsoft Graph (replaces Basic Auth for O365) ──────────

        /// <summary>
        /// When true, sends via Microsoft Graph API instead of SmtpClient.
        /// Requires TenantId, ClientId, ClientSecret.
        /// </summary>
        [JsonPropertyName("useOAuth2")]
        public bool UseOAuth2 { get; set; }

        /// <summary>Azure AD tenant ID (GUID or domain).</summary>
        [JsonPropertyName("tenantId")]
        public string TenantId { get; set; } = string.Empty;

        /// <summary>App registration client ID.</summary>
        [JsonPropertyName("clientId")]
        public string ClientId { get; set; } = string.Empty;

        /// <summary>Client secret — encrypted via CredentialProtector.</summary>
        [StoredSecret]
        [JsonPropertyName("clientSecret")]
        public string ClientSecret { get; set; } = string.Empty;
    }

    public class TeamsWebhookChannelConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        /// <summary>
        /// Microsoft Teams Incoming Webhook URL. Encrypted via CredentialProtector.
        /// </summary>
        [StoredSecret]
        [JsonPropertyName("webhookUrl")]
        public string WebhookUrl { get; set; } = string.Empty;

        /// <summary>
        /// Minimum severity to post to Teams: info, warning, critical
        /// </summary>
        [JsonPropertyName("minimumSeverity")]
        public string MinimumSeverity { get; set; } = "warning";
    }

    public class SlackChannelConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        /// <summary>
        /// Slack Incoming Webhook URL. Encrypted via CredentialProtector.
        /// </summary>
        [StoredSecret]
        [JsonPropertyName("webhookUrl")]
        public string WebhookUrl { get; set; } = string.Empty;

        [JsonPropertyName("channel")]
        public string Channel { get; set; } = string.Empty;

        [JsonPropertyName("username")]
        public string Username { get; set; } = "SQLTriage";

        [JsonPropertyName("minimumSeverity")]
        public string MinimumSeverity { get; set; } = "warning";
    }

    public class WebhookChannelConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        /// <summary>
        /// Generic HTTP POST endpoint URL. Encrypted via CredentialProtector.
        /// </summary>
        [StoredSecret]
        [JsonPropertyName("url")]
        public string Url { get; set; } = string.Empty;

        /// <summary>
        /// Optional Bearer token or API key for Authorization header. Encrypted.
        /// </summary>
        [StoredSecret]
        [JsonPropertyName("authToken")]
        public string AuthToken { get; set; } = string.Empty;

        /// <summary>
        /// Custom headers as key=value pairs, one per line. Sealed whole: a line can carry an Authorization header.
        /// </summary>
        [StoredSecret]
        [JsonPropertyName("customHeaders")]
        public string CustomHeaders { get; set; } = string.Empty;

        [JsonPropertyName("minimumSeverity")]
        public string MinimumSeverity { get; set; } = "warning";
    }

    public class PagerDutyChannelConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        /// <summary>
        /// PagerDuty Events API v2 integration/routing key. Encrypted.
        /// </summary>
        [StoredSecret]
        [JsonPropertyName("routingKey")]
        public string RoutingKey { get; set; } = string.Empty;

        /// <summary>
        /// Minimum severity to trigger PagerDuty: warning, critical
        /// </summary>
        [JsonPropertyName("minimumSeverity")]
        public string MinimumSeverity { get; set; } = "critical";
    }

    public class ServiceNowChannelConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        /// <summary>
        /// ServiceNow instance URL (e.g. https://mycompany.service-now.com).
        /// </summary>
        [JsonPropertyName("instanceUrl")]
        public string InstanceUrl { get; set; } = string.Empty;

        /// <summary>
        /// ServiceNow API username. Encrypted.
        /// </summary>
        [StoredSecret]
        [JsonPropertyName("username")]
        public string Username { get; set; } = string.Empty;

        /// <summary>
        /// ServiceNow API password. Encrypted.
        /// </summary>
        [StoredSecret]
        [JsonPropertyName("password")]
        public string Password { get; set; } = string.Empty;

        /// <summary>
        /// Table to create incidents in (default: incident).
        /// </summary>
        [JsonPropertyName("table")]
        public string Table { get; set; } = "incident";

        /// <summary>
        /// Assignment group for created incidents.
        /// </summary>
        [JsonPropertyName("assignmentGroup")]
        public string AssignmentGroup { get; set; } = string.Empty;

        /// <summary>
        /// Caller ID (sys_id or user name) for created incidents.
        /// </summary>
        [JsonPropertyName("callerId")]
        public string CallerId { get; set; } = string.Empty;

        [JsonPropertyName("minimumSeverity")]
        public string MinimumSeverity { get; set; } = "critical";
    }

    public class WhatsAppChannelConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }

        /// <summary>
        /// WhatsApp Business Phone Number ID (from Meta Business dashboard).
        /// </summary>
        [JsonPropertyName("phoneNumberId")]
        public string PhoneNumberId { get; set; } = string.Empty;

        /// <summary>
        /// Permanent access token for the WhatsApp Business API. Encrypted via CredentialProtector.
        /// </summary>
        [StoredSecret]
        [JsonPropertyName("accessToken")]
        public string AccessToken { get; set; } = string.Empty;

        /// <summary>
        /// Recipient phone numbers in E.164 format (e.g. +1234567890). Comma-separated in UI.
        /// </summary>
        [JsonPropertyName("recipientNumbers")]
        public List<string> RecipientNumbers { get; set; } = new();

        /// <summary>
        /// Pre-approved message template name (e.g. "sql_alert_notification").
        /// </summary>
        [JsonPropertyName("templateName")]
        public string TemplateName { get; set; } = string.Empty;

        /// <summary>
        /// Template language code (e.g. "en_US", "en").
        /// </summary>
        [JsonPropertyName("templateLanguage")]
        public string TemplateLanguage { get; set; } = "en_US";

        [JsonPropertyName("minimumSeverity")]
        public string MinimumSeverity { get; set; } = "critical";
    }
}
