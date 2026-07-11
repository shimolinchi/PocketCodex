using System.Text.Json.Serialization;

namespace PocketAgents.Core;

public sealed class TelegramUpdatesResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("result")]
    public List<TelegramUpdate> Result { get; set; } = [];
}

public sealed class TelegramUpdate
{
    [JsonPropertyName("update_id")]
    public long UpdateId { get; set; }

    [JsonPropertyName("message")]
    public TelegramMessage? Message { get; set; }

    [JsonPropertyName("callback_query")]
    public TelegramCallbackQuery? CallbackQuery { get; set; }
}

public sealed class TelegramMessage
{
    [JsonPropertyName("message_id")]
    public long MessageId { get; set; }

    [JsonPropertyName("from")]
    public TelegramUser? From { get; set; }

    [JsonPropertyName("chat")]
    public TelegramChat Chat { get; set; } = new();

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("caption")]
    public string? Caption { get; set; }

    [JsonPropertyName("document")]
    public TelegramDocument? Document { get; set; }

    [JsonPropertyName("photo")]
    public List<TelegramPhotoSize>? Photo { get; set; }
}

public sealed class TelegramDocument
{
    [JsonPropertyName("file_id")]
    public string FileId { get; set; } = "";

    [JsonPropertyName("file_name")]
    public string? FileName { get; set; }

    [JsonPropertyName("mime_type")]
    public string? MimeType { get; set; }

    [JsonPropertyName("file_size")]
    public long? FileSize { get; set; }
}

public sealed class TelegramPhotoSize
{
    [JsonPropertyName("file_id")]
    public string FileId { get; set; } = "";

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("file_size")]
    public long? FileSize { get; set; }
}

public sealed class TelegramUser
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("username")]
    public string? Username { get; set; }
}

public sealed class TelegramChat
{
    [JsonPropertyName("id")]
    public long Id { get; set; }
}

public sealed class TelegramCallbackQuery
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("from")]
    public TelegramUser From { get; set; } = new();

    [JsonPropertyName("message")]
    public TelegramMessage? Message { get; set; }

    [JsonPropertyName("data")]
    public string? Data { get; set; }
}

public sealed class ReplyKeyboardMarkup
{
    [JsonPropertyName("keyboard")]
    public List<List<KeyboardButton>> Keyboard { get; set; } = [];

    [JsonPropertyName("resize_keyboard")]
    public bool ResizeKeyboard { get; set; } = true;

    [JsonPropertyName("is_persistent")]
    public bool IsPersistent { get; set; } = true;
}

public sealed class KeyboardButton
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = "";
}

public sealed class InlineKeyboardMarkup
{
    [JsonPropertyName("inline_keyboard")]
    public List<List<InlineKeyboardButton>> InlineKeyboard { get; set; } = [];
}

public sealed class InlineKeyboardButton
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("callback_data")]
    public string CallbackData { get; set; } = "";
}

public sealed class ReplyKeyboardRemove
{
    [JsonPropertyName("remove_keyboard")]
    public bool RemoveKeyboard { get; set; } = true;
}

public sealed class TelegramFileResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("result")]
    public TelegramFileInfo? Result { get; set; }
}

public sealed class TelegramMessageResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("result")]
    public TelegramMessage? Result { get; set; }
}

public sealed class TelegramFileInfo
{
    [JsonPropertyName("file_id")]
    public string FileId { get; set; } = "";

    [JsonPropertyName("file_unique_id")]
    public string? FileUniqueId { get; set; }

    [JsonPropertyName("file_size")]
    public long? FileSize { get; set; }

    [JsonPropertyName("file_path")]
    public string? FilePath { get; set; }
}
