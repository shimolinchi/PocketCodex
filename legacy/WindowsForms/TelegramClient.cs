using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PocketAgents.App;

public sealed class TelegramClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _botToken;
    private readonly HttpClient _httpClient;

    public TelegramClient(string botToken, ProxyConfig proxyConfig)
    {
        _botToken = botToken;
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
        string url = ApiUrl("getUpdates");
        var body = new
        {
            offset,
            timeout = timeoutSeconds,
            allowed_updates = new[] { "message", "callback_query" }
        };
        TelegramUpdatesResponse? response = await PostJsonAsync<TelegramUpdatesResponse>(url, body, cancellationToken);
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
        return SendMessageAsync(chatId, text, replyMarkup: (InlineKeyboardMarkup?)null, cancellationToken);
    }

    public Task<TelegramMessage?> SendMessageAndGetAsync(long chatId, string text, CancellationToken cancellationToken)
    {
        return SendMessageAndGetAsync(chatId, text, replyMarkup: null, replyToMessageId: null, cancellationToken);
    }

    public Task<TelegramMessage?> SendReplyAndGetAsync(
        long chatId,
        long replyToMessageId,
        string text,
        CancellationToken cancellationToken)
    {
        return SendMessageAndGetAsync(chatId, text, replyMarkup: null, replyToMessageId, cancellationToken);
    }

    public async Task SendMessageAsync(
        long chatId,
        string text,
        InlineKeyboardMarkup? replyMarkup,
        CancellationToken cancellationToken)
    {
        await SendMessageAndGetAsync(chatId, text, replyMarkup, replyToMessageId: null, cancellationToken);
    }

    public async Task SendMessageAsync(
        long chatId,
        string text,
        ReplyKeyboardMarkup replyMarkup,
        CancellationToken cancellationToken)
    {
        await SendMessageAndGetAsync(chatId, text, replyMarkup, replyToMessageId: null, parseMode: null, cancellationToken);
    }

    public async Task SendMessageAsync(
        long chatId,
        string text,
        ReplyKeyboardRemove replyMarkup,
        CancellationToken cancellationToken)
    {
        await SendMessageAndGetAsync(chatId, text, replyMarkup, replyToMessageId: null, parseMode: null, cancellationToken);
    }

    public async Task<TelegramMessage?> SendMessageAndGetAsync(
        long chatId,
        string text,
        InlineKeyboardMarkup? replyMarkup,
        long? replyToMessageId,
        CancellationToken cancellationToken)
    {
        return await SendMessageAndGetAsync(chatId, text, replyMarkup, replyToMessageId, parseMode: null, cancellationToken);
    }

    public async Task<TelegramMessage?> SendHtmlMessageAndGetAsync(
        long chatId,
        string html,
        CancellationToken cancellationToken)
    {
        return await SendMessageAndGetAsync(chatId, html, replyMarkup: null, replyToMessageId: null, parseMode: "HTML", cancellationToken);
    }

    public async Task<TelegramMessage?> SendHtmlMessageAndGetAsync(
        long chatId,
        string html,
        InlineKeyboardMarkup? replyMarkup,
        CancellationToken cancellationToken)
    {
        return await SendMessageAndGetAsync(chatId, html, replyMarkup, replyToMessageId: null, parseMode: "HTML", cancellationToken);
    }

    private async Task<TelegramMessage?> SendMessageAndGetAsync(
        long chatId,
        string text,
        object? replyMarkup,
        long? replyToMessageId,
        string? parseMode,
        CancellationToken cancellationToken)
    {
        return await SendMessageAndGetAsyncCore(chatId, text, replyMarkup, replyToMessageId, parseMode, cancellationToken);
    }

    private async Task<TelegramMessage?> SendMessageAndGetAsync(
        long chatId,
        string text,
        InlineKeyboardMarkup? replyMarkup,
        long? replyToMessageId,
        string? parseMode,
        CancellationToken cancellationToken)
    {
        return await SendMessageAndGetAsyncCore(chatId, text, replyMarkup, replyToMessageId, parseMode, cancellationToken);
    }

    private async Task<TelegramMessage?> SendMessageAndGetAsyncCore(
        long chatId,
        string text,
        object? replyMarkup,
        long? replyToMessageId,
        string? parseMode,
        CancellationToken cancellationToken)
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

        if (replyToMessageId is not null)
        {
            body["reply_to_message_id"] = replyToMessageId.Value;
            body["allow_sending_without_reply"] = true;
        }

        if (!string.IsNullOrWhiteSpace(parseMode))
        {
            body["parse_mode"] = parseMode;
        }

        TelegramMessageResponse? response = await PostJsonAsync<TelegramMessageResponse>(ApiUrl("sendMessage"), body, cancellationToken);
        return response?.Result;
    }

    public async Task AnswerCallbackQueryAsync(string callbackQueryId, string text, CancellationToken cancellationToken)
    {
        await PostJsonAsync<object>(ApiUrl("answerCallbackQuery"), new
        {
            callback_query_id = callbackQueryId,
            text
        }, cancellationToken);
    }

    public async Task SendChatActionAsync(long chatId, string action, CancellationToken cancellationToken)
    {
        await PostJsonAsync<object>(ApiUrl("sendChatAction"), new
        {
            chat_id = chatId,
            action
        }, cancellationToken);
    }

    public async Task EditMessageTextAsync(
        long chatId,
        long messageId,
        string text,
        CancellationToken cancellationToken)
    {
        await EditMessageTextAsync(chatId, messageId, text, replyMarkup: null, cancellationToken);
    }

    public async Task EditMessageTextAsync(
        long chatId,
        long messageId,
        string text,
        InlineKeyboardMarkup? replyMarkup,
        CancellationToken cancellationToken)
    {
        await EditMessageTextCoreAsync(chatId, messageId, text, replyMarkup, parseMode: null, cancellationToken);
    }

    public async Task EditHtmlMessageTextAsync(
        long chatId,
        long messageId,
        string html,
        InlineKeyboardMarkup? replyMarkup,
        CancellationToken cancellationToken)
    {
        await EditMessageTextCoreAsync(chatId, messageId, html, replyMarkup, parseMode: "HTML", cancellationToken);
    }

    private async Task EditMessageTextCoreAsync(
        long chatId,
        long messageId,
        string text,
        InlineKeyboardMarkup? replyMarkup,
        string? parseMode,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId,
            ["text"] = text.Length > 3900 ? $"{text[..3900]}\n..." : text
        };

        if (replyMarkup is not null)
        {
            body["reply_markup"] = replyMarkup;
        }

        if (!string.IsNullOrWhiteSpace(parseMode))
        {
            body["parse_mode"] = parseMode;
        }

        await PostJsonAsync<object>(ApiUrl("editMessageText"), body, cancellationToken);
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
        return $"https://api.telegram.org/bot{_botToken}/{method}";
    }

    private string FileUrl(string filePath)
    {
        return $"https://api.telegram.org/file/bot{_botToken}/{filePath}";
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}

public sealed class TelegramConflictException(string message) : Exception(message);
