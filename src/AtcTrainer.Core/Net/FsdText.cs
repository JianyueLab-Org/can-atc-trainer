using System.Globalization;

namespace AtcTrainer.Core.Net;

/// <summary>频率写法转换，以及把管制员发来的文字识别成对某架机的指令。</summary>
public static class FsdText
{
    /// <summary>"120.600" / "120.6" → "@20600"；空或非法返回空串。已经是 "@20600" 形式的原样返回。</summary>
    public static string Recipient(string frequency)
    {
        frequency = (frequency ?? "").Trim();
        if (frequency.Length == 6 && frequency[0] == '@' && frequency[1..].All(char.IsAsciiDigit)) return frequency;
        return decimal.TryParse(frequency, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mhz) && mhz is >= 118 and < 200
            ? "@" + ((int)Math.Round(mhz * 1000) - 100000).ToString("D5", CultureInfo.InvariantCulture)
            : "";
    }

    /// <summary>"@20600" → "120.600"。</summary>
    public static string Display(string recipient) =>
        recipient.Length == 6 && recipient[0] == '@' ? $"1{recipient[1..3]}.{recipient[3..]}" : recipient;

    /// <summary>
    /// 频率文字 “CCA123 FH 090” / “CCA123, FH 090” 会被每条连接各收到一次，只有被点名的那条（Receiver）返回 true，
    /// 所以一条消息只执行一次。发给某架机的私聊也接受，呼号可省略。
    /// 只认管制席位（呼号带下划线）发来的，机组和服务器的文字不算；本程序自己的机发出的文字 FsdLink 已经滤掉。
    /// </summary>
    /// <param name="commandRecipient">指令频率，"@20600" 形式；空 = 不接受频率文字，但仍接受私聊。</param>
    public static bool TryParseCommand(TextMessage message, string commandRecipient, out string callsign, out string command)
    {
        callsign = message.Receiver;
        command = "";
        if (!message.Sender.Contains('_') || message.Sender.Equals(message.Receiver, StringComparison.OrdinalIgnoreCase)) return false;

        var text = message.Text.Trim();
        var addressed = StripCallsign(text, message.Receiver);
        if (message.Recipient.Equals(message.Receiver, StringComparison.OrdinalIgnoreCase))
            command = addressed ?? text;
        else if (addressed is not null && commandRecipient.Length > 0 && message.Recipient.Split('&').Contains(commandRecipient))
            command = addressed;
        return command.Length > 0;
    }

    private static string? StripCallsign(string text, string callsign)
    {
        if (!text.StartsWith(callsign, StringComparison.OrdinalIgnoreCase)) return null;
        if (text.Length == callsign.Length) return "";
        return text[callsign.Length] is ' ' or '\t' or ',' or '，' ? text[callsign.Length..].Trim(' ', '\t', ',', '，') : null;
    }
}
