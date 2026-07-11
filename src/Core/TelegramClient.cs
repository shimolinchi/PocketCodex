using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PocketAgents.Core;

public sealed class TelegramClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _botToken;
    private readonly string _apiBaseUrl;
    private readonly string _fileBaseUrl;
    private readonly HttpClient _httpClient;

    public TelegramClient(string botToken, ProxyConfig proxyConfig, TelegramConfig? telegramConfig = null)
    {
        _botToken = botToken;
        _apiBaseUrl = NormalizeBaseUrl(telegramConfig?.ApiBaseUrl, "https://api.telegram.org");
        _fileBaseUrl = NormalizeBaseUrl(telegramConfig?.FileBaseUrl, "https://api.telegram.org/file");
        var handler = new HttpClientHandler();
        string proxy = proxyConfig.HttpsProxy;
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }

        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(90)
        };
    }

    public async Task<List<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken cancellationToken)
    {
        TelegramUpdatesResponse? response = await PostJsonAsync<TelegramUpdatesResponse>(ApiUrl("getUpdates"), new
        {
            offset,
            timeout = timeoutSeconds,
            allowed_updates = new[] { "message", "callback_query" }
        }, cancellationToken);
        return response?.Result ?? [];
    }

    public async Task DeleteWebhookAsync(CancellationToken cancellationToken)
    {
        await PostJsonAsync<object>(ApiUrl("deleteWebhook"), new
        {
            drop_pending_updates = false
        }, cancellationToken);
    }

    public Task SendMessageAsync(long chatId, string text, CancellationToken cancellationToken)
    {
        return SendMessageAsync(chatId, text, replyMarkup: null, cancellationToken);
    }

    public async Task SendMessageAsync(long chatId, string text, object? replyMarkup, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["text"] = text.Length > 3900 ? $"{text[..3900]}\n..." : text
        };

        if (replyMarkup is not null)
        {
            body["reply_markup"] = replyMarkup;
        }

        await PostJsonAsync<TelegramMessageResponse>(ApiUrl("sendMessage"), body, cancellationToken);
    }

    public async Task SendChatActionAsync(long chatId, string action, CancellationToken cancellationToken)
    {
        await PostJsonAsync<object>(ApiUrl("sendChatAction"), new
        {
            chat_id = chatId,
            action
        }, cancellationToken);
    }

    public async Task AnswerCallbackQueryAsync(string callbackQueryId, string text, CancellationToken cancellationToken)
    {
        await PostJsonAsync<object>(ApiUrl("answerCallbackQuery"), new
        {
            callback_query_id = callbackQueryId,
            text
        }, cancellationToken);
    }

    public async Task DeleteMessageAsync(long chatId, long messageId, CancellationToken cancellationToken)
    {
        await PostJsonAsync<object>(ApiUrl("deleteMessage"), new
        {
            chat_id = chatId,
            message_id = messageId
        }, cancellationToken);
    }

    public async Task SendDocumentAsync(long chatId, string filePath, CancellationToken cancellationToken)
    {
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(chatId.ToString()), "chat_id");
        await using FileStream stream = File.OpenRead(filePath);
        using var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/octet-stream");
        content.Add(fileContent, "document", Path.GetFileName(filePath));
        using HttpResponseMessage response = await _httpClient.PostAsync(ApiUrl("sendDocument"), content, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task<TelegramFileInfo> GetFileAsync(string fileId, CancellationToken cancellationToken)
    {
        TelegramFileResponse? response = await PostJsonAsync<TelegramFileResponse>(ApiUrl("getFile"), new
        {
            file_id = fileId
        }, cancellationToken);

        return response?.Result ?? throw new InvalidOperationException("Telegram did not return file info.");
    }

    public async Task DownloadFileAsync(string filePath, string destinationPath, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        using HttpResponseMessage response = await _httpClient.GetAsync(FileUrl(filePath), cancellationToken);
        response.EnsureSuccessStatusCode();
        await using FileStream stream = new(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read);
        await response.Content.CopyToAsync(stream, cancellationToken);
    }

    private async Task<T?> PostJsonAsync<T>(string url, object body, CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(body, JsonOptions);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _httpClient.PostAsync(url, content, cancellationToken);
        string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new TelegramConflictException(
                "Telegram returned 409 Conflict. Another program is already polling this bot token, or a webhook is still active. Stop other bot processes using the same token. Telegram response: "
                + responseBody);
        }

        response.EnsureSuccessStatusCode();

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
    }

    private string ApiUrl(string method)
    {
        return $"{_apiBaseUrl}/bot{_botToken}/{method}";
    }

    private string FileUrl(string filePath)
    {
        return $"{_fileBaseUrl}/bot{_botToken}/{filePath}";
    }

    private static string NormalizeBaseUrl(string? value, string fallback)
    {
        string result = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        return result.TrimEnd('/');
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}

public sealed class TelegramConflictException(string message) : Exception(message);
