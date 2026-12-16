using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BrAIn.Mcp;

namespace BrAIn.Browser.Help;

/// <summary>What a helper with control may not do by themselves. The person being helped can always do it with their own click.</summary>
internal static partial class HelpRules
{
    private const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // How an account is protected, and who else gets into it: what someone who means harm goes for first.
    [GeneratedRegex(@"\b(turn\s+off|disable|remove|change|reset|edit|add|update|create|generate|show|view|reveal)\b.{0,40}\b(2fa|two[- ]?(factor|step)|2[- ]?step|authenticator|verification|password|passkey|security\s+key|recovery|backup\s+codes?|forwarding|app\s+passwords?|trusted|delegate|phone\s+number|e-?mail\s+address|api\s+key)\b|\b(allow|grant|give)\s+(remote\s+)?access\b|\bremote\s+(access|control)\b|\bexport\b.{0,20}\b(passwords?|data|contacts|keys?)\b|\binstall\b|\bsign\s+out\s+(of\s+)?(all|every)|\blog\s+out\s+(of\s+)?(all|every)", Rx)]
    private static partial Regex Protection();

    // The same in other languages: a button that names a password at all changes, shows or resets one.
    [GeneratedRegex(@"парол|двухфактор|двухэтап|პაროლ|ორეტაპიან|ორფაქტორ|passwor[dt]\w*\s+\p{L}|kennwort|zwei-faktor|contraseñ|mot\s+de\s+passe|senha|hasł|şifre|parola|wachtwoord|lösenord|salasana|jelszó|heslo|κωδικ|密码|密碼|パスワード|비밀번호", Rx)]
    private static partial Regex ProtectionElsewhere();

    // Stricter than what an AI agent is asked about (Seatbelt): someone else's hands, so also what merely leads to paying, deleting or sending.
    [GeneratedRegex(@"\b(send\s+money|top\s*up|cash\s*out|add\s+(a\s+)?(card|bank|payment)\w*|place\s+(a\s+)?bid|invest|trade|sell|swap|renew|start\s+(free\s+)?trial|save\s+and\s+pay|redeem|gift\s+cards?)\b|გადარიცხ|გადახდ|გადაიხად|იყიდ|ყიდვ|შეიძინ|შეუკვეთ|შეკვეთ|თანხის|перев(од|ест)|оплат|заплат|купить|пополнить|снять\s+деньги|überweis|zahlen\b|bestellen|virement|transf[eé]r|acheter|payer|bonific|pagar|comprar|przelew|zapłać", Rx)]
    private static partial Regex Pays();
    [GeneratedRegex(@"\b(delete\w*|remove\s+(my\s+|this\s+)?(account|user|device|card|address|photos?|files?|members?|all|everything|permanently)|discard|wipe|empty\s+(trash|bin)|clear\s+(all|everything|history|data)|format|factory\s+reset|uninstall|cancel\s+\w*\s*(order|booking|reservation|appointment|membership))\b|წაშლ|წაშალ|удал|очистить|стереть|entfernen|lösch|supprim|effacer|eliminar|borrar|apagar|usuń", Rx)]
    private static partial Regex Deletes();
    [GeneratedRegex(@"\b(share|forward|invite|comment|e-?mail\s+(this|it|to)|call\s+now|sign(\s+and)?\s+(document|contract|here|now))\b|გაგზავნ|გამოაქვეყნ|გაზიარ|отправ|опубликов|поделиться|ответить|senden|teilen|envoyer|partager|enviar|compartir|compartilhar|wyślij|udostępnij", Rx)]
    private static partial Regex Sends();

    // Banks, payment and crypto: there is no control at all here, only looking and pointing. By the address, and by what the page calls itself.
    [GeneratedRegex(@"bank(?!rupt)|banque|banco|banca|paypal|sparkasse|raiffeisen|volksbank|creditunion|wallet|(^|\.)(wise|revolut|monzo|n26|venmo|zellepay|cash|stripe|payoneer|skrill|neteller|coinbase|binance|kraken|bybit|okx|kucoin|bitstamp|bitfinex|crypto|metamask|blockchain|ledger|trezor|westernunion|moneygram|remitly|chase|wellsfargo|citi|barclays|barclaycard|hsbc|santander|capitalone|americanexpress|schwab|fidelity|vanguard|etrade|robinhood|klarna|bog|mybog|tbcpay|tbc|payze|emoney|credo|unipay|qiwi|yoomoney|privat24|monobank|tinkoff|vtb|halifax|lloyds|natwest|rbs|tsb|nationwide|starling|monese|chime|sofi|ally|usaa|pnc|truist|synchrony|discover|nab|anz|westpac|rbc|rbcroyalbank|scotiaonline|bmo|cibc|desjardins|tangerine|ing|ingdiba|dkb|comdirect|consorsbank|postfinance|ubs|bbva|unicredit|bnpparibas|societegenerale|creditagricole|labanquepostale|boursorama|boursobank|intesasanpaolo|abnamro|rabobank|bunq|knab|nordea|swedbank|seb|danskebank|handelsbanken|dnb|paysera|trading212|etoro|degiro|interactivebrokers|ibkr|webull|tdameritrade|mercadopago|nubank|itau|bradesco|paytm|phonepe|alipay|gpay|ebanking|netbanking|onlinebanking)\.|(^|\.)(td\.com|gemini\.com|gate\.io|tbank\.ru|alfa\w*\.ru)$|(^|\.)pay\.|(^|[.-])(e-?banking|banking|ibank|netbank)[.-]", Rx)]
    private static partial Regex MoneyHost();
    [GeneratedRegex(@"\b(online|internet|mobile|personal|business|net|home|e)[\s-]?banking\b|\bbanking\b|\bcredit\s+union\b|ბანკინგ|ინტერნეტ[\s-]?ბანკ|მობაილ[\s-]?ბანკ|банкинг|интернет[\s-]?банк|личный\s+кабинет\s+.{0,20}банк|\b(crypto|bitcoin)\s*(wallet|exchange)\b|(^|[|·•–—:-])\s*([\p{L}\p{N}&'.]+\s+){0,3}(bank|ბანკი|банк)\s*($|[|·•–—:-])|(^|[|·•–—:-])\s*(bank|banco|banca|banque|банк)\s+(of\s+|de\s+)?[\p{L}\p{N}&'.]+(\s+[\p{L}\p{N}&'.]+)?\s*($|[|·•–—:-])", Rx)]
    private static partial Regex MoneyTitle();

    public static bool Money(string? url, string? title = null)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) && MoneyHost().IsMatch(u.Host) || title is { Length: > 0 } && MoneyTitle().IsMatch(title);

    /// <summary>Null: fine. Otherwise why only the person themselves may press it, and what it is called. <paramref name="f"/> comes from the
    /// page script (help-page.js, facts()): everything around the point that a press would reach is named in "all", from the inside out.</summary>
    public static (string Why, string Name)? Why(JsonElement f, string? url)
    {
        BeltFacts? facts = null;
        try { facts = f.Deserialize<BeltFacts>(); } catch (JsonException) { }
        if (facts is null || f.ValueKind != JsonValueKind.Object || !f.TryGetProperty("all", out var all) || all.ValueKind != JsonValueKind.Array) return ("can't be checked", "");
        if (f.TryGetProperty("blank", out var blank) && blank.ValueKind == JsonValueKind.True) return ("doesn't say what it does", "This button");
        if (Seatbelt.Classify("browser_click", null, facts, url) is { } form) return (form, facts.Name ?? "");
        foreach (var one in all.EnumerateArray())
            if (one.ValueKind == JsonValueKind.String && one.GetString() is { Length: > 0 } name && Named(name, url) is { } why) return (why, name);
        return null;
    }

    private static string? Named(string name, string? url)
        => Seatbelt.Classify("browser_click", null, new BeltFacts { Tag = "button", Role = "button", Name = name }, url)
            ?? (Protection().IsMatch(name) || ProtectionElsewhere().IsMatch(name) ? "changes who can get into an account or what is on this computer"
            : Pays().IsMatch(name) ? "looks like a payment or purchase"
            : Deletes().IsMatch(name) ? "looks like a deletion"
            : Sends().IsMatch(name) ? "looks like sending or publishing" : null);

    public static bool Shareable(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    public static string Site(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return "";
        var h = u.IdnHost.ToLowerInvariant();
        if (h.StartsWith("www.", StringComparison.Ordinal)) h = h[4..];
        return u.IsDefaultPort ? h : h + ":" + u.Port;
    }

    /// <summary>Control is given for one site. Its own subdomains belong to it; anything else needs a new yes.</summary>
    public static bool SameSite(string given, string now)
        => given.Length > 0 && now.Length > 0 && (given == now || now.EndsWith("." + given, StringComparison.Ordinal) || given.EndsWith("." + now, StringComparison.Ordinal) && now.Contains('.'));

    /// <summary>The name a helper typed, fit to stand in BrAIn's own toolbar: one short line of ordinary characters.</summary>
    public static string Name(string? typed, int most = 24)
    {
        var s = new StringBuilder();
        foreach (var r in (typed ?? "").Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            var c = Rune.GetUnicodeCategory(r);
            if (c is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue; // also the marks that turn text around
            s.Append(c == UnicodeCategory.SpaceSeparator ? " " : r.ToString());
            if (s.Length >= most) break;
        }
        var name = Regex.Replace(s.ToString(), " +", " ").Trim();
        return name.Length == 0 ? "Someone" : name;
    }
}
