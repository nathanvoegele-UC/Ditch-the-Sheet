using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace TestingCsharpGUI;

internal sealed record JobPostingDetails(
    string Role,
    string Company,
    string Location,
    string WorkMode,
    decimal? PayAmount,
    string PayType,
    string Description,
    string SalaryText = "",
    string ApplicationUrl = "");

internal static partial class JobPostingImporter
{
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    private const int MaximumRedirects = 5;

    private static readonly HttpClient HttpClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    public static bool TryValidateUrl(string? value, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out Uri? parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || parsed.Port != 443
            || !IsSupportedHost(parsed.IdnHost))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    public static async Task<JobPostingDetails> FetchAsync(Uri initialUri)
    {
        if (!TryValidateUrl(initialUri.AbsoluteUri, out Uri? validatedInitialUri)
            || validatedInitialUri is null)
        {
            throw new ArgumentException("Only HTTPS job URLs from LinkedIn or Handshake are supported.",
                nameof(initialUri));
        }

        Uri currentUri = validatedInitialUri;
        for (int redirectCount = 0; ; redirectCount++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.UserAgent.ParseAdd("DitchTheSheet/1.0");
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");

            using HttpResponseMessage response = await HttpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead);

            if (IsRedirect(response.StatusCode))
            {
                if (redirectCount >= MaximumRedirects
                    || response.Headers.Location is not Uri location)
                {
                    throw new HttpRequestException("The job page redirected too many times.");
                }

                Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (!TryValidateUrl(nextUri.AbsoluteUri, out Uri? validatedUri) || validatedUri is null)
                {
                    if (IsLinkedInHost(validatedInitialUri.IdnHost)
                        && nextUri.Scheme is "https" or "http"
                        && string.IsNullOrEmpty(nextUri.UserInfo))
                    {
                        return new JobPostingDetails(
                            string.Empty,
                            string.Empty,
                            string.Empty,
                            string.Empty,
                            null,
                            "Yearly",
                            string.Empty,
                            ApplicationUrl: nextUri.AbsoluteUri);
                    }

                    throw new HttpRequestException(
                        "The job page redirected to a site that is not supported.");
                }

                currentUri = validatedUri;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    string siteName = IsLinkedInHost(currentUri.IdnHost) ? "LinkedIn" : "Handshake";
                    string retryMessage = response.Headers.RetryAfter?.Delta is TimeSpan delay
                        ? $" Try again in about {Math.Max(1, (int)Math.Ceiling(delay.TotalMinutes))} minute(s)."
                        : response.Headers.RetryAfter?.Date is DateTimeOffset retryAt
                            ? $" Try again after {retryAt.LocalDateTime:t}."
                            : string.Empty;
                    throw new HttpRequestException(
                        $"{siteName} is rate limiting automated requests (HTTP 429).{retryMessage} " +
                        $"To continue without repeated fetch requests, open {siteName} in the app's embedded browser " +
                        "and use Parse this job on the visible posting.");
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    || (int)response.StatusCode == 999)
                {
                    throw new HttpRequestException(
                        $"The site blocked automated access (HTTP {(int)response.StatusCode}). " +
                        "Open the posting in a browser and enter its details manually.");
                }

                response.EnsureSuccessStatusCode();
            }

            if (response.Content.Headers.ContentLength > MaximumResponseBytes)
            {
                throw new HttpRequestException("The job page is too large to import.");
            }

            string html = await ReadLimitedContentAsync(response.Content);
            if (IsSignInPage(html))
            {
                throw new HttpRequestException(
                    "This posting redirected to a sign-in page. The importer can only read publicly accessible pages.");
            }

            return ParseJobPosting(html, currentUri);
        }
    }

    private static async Task<string> ReadLimitedContentAsync(HttpContent content)
    {
        await using Stream stream = await content.ReadAsStreamAsync();
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int bytesRead;
        while ((bytesRead = await stream.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + bytesRead > MaximumResponseBytes)
            {
                throw new HttpRequestException("The job page is too large to import.");
            }

            buffer.Write(chunk, 0, bytesRead);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static JobPostingDetails ParseJobPosting(string html, Uri sourceUrl)
    {
        JobPostingDetails? structuredDetails = null;
        foreach (Match script in JsonLdScriptRegex().Matches(html))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(
                    HttpUtility.HtmlDecode(script.Groups[1].Value));
                if (TryFindJobPosting(document.RootElement, out JobPostingDetails? details))
                {
                    structuredDetails = details;
                    break;
                }
            }
            catch (JsonException)
            {
                // Ignore malformed structured data and continue with other page metadata.
            }
        }

        JobPostingDetails metadata = ParseTitleMetadata(html);
        string description = FirstNonEmpty(
            ExtractJobDescription(html),
            FirstNonEmpty(
                structuredDetails?.Description ?? string.Empty,
                GetMetadata(html, "description")
                    ?? GetMetadata(html, "og:description")
                    ?? GetMetadata(html, "twitter:description")
                    ?? string.Empty));
        JobPostingDetails descriptionDetails = ParseDescriptionDetails(description);

        return new JobPostingDetails(
            FirstNonEmpty(structuredDetails?.Role ?? string.Empty, metadata.Role),
            FirstNonEmpty(structuredDetails?.Company ?? string.Empty, metadata.Company),
            FirstNonEmpty(
                structuredDetails?.Location ?? string.Empty,
                FirstNonEmpty(metadata.Location, descriptionDetails.Location)),
            FirstNonEmpty(
                structuredDetails?.WorkMode ?? string.Empty,
                FirstNonEmpty(metadata.WorkMode, descriptionDetails.WorkMode)),
            structuredDetails?.PayAmount ?? metadata.PayAmount ?? descriptionDetails.PayAmount,
            structuredDetails?.PayAmount is not null
                ? structuredDetails.PayType
                : metadata.PayAmount is not null
                    ? metadata.PayType
                    : descriptionDetails.PayType,
            description,
            FirstNonEmpty(
                descriptionDetails.SalaryText,
                FirstNonEmpty(
                    structuredDetails?.SalaryText ?? string.Empty,
                    structuredDetails?.PayAmount is decimal structuredPay
                        ? FormatPayAmount(structuredPay, structuredDetails.PayType)
                        : string.Empty)),
            ExtractApplicationUrl(html, sourceUrl));
    }

    private static bool TryFindJobPosting(JsonElement element, out JobPostingDetails details)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (TryFindJobPosting(item, out details))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            if (IsJobPosting(element))
            {
                details = ReadJobPosting(element);
                return true;
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.NameEquals("@graph")
                    && TryFindJobPosting(property.Value, out details))
                {
                    return true;
                }
            }
        }

        details = new JobPostingDetails(
            string.Empty, string.Empty, string.Empty, string.Empty, null, "Yearly", string.Empty);
        return false;
    }

    private static bool IsJobPosting(JsonElement element)
    {
        if (!element.TryGetProperty("@type", out JsonElement type))
        {
            return false;
        }

        return type.ValueKind == JsonValueKind.String
            ? type.GetString()?.EndsWith("JobPosting", StringComparison.OrdinalIgnoreCase) == true
            : type.ValueKind == JsonValueKind.Array
                && type.EnumerateArray().Any(item =>
                    item.ValueKind == JsonValueKind.String
                    && item.GetString()?.EndsWith("JobPosting", StringComparison.OrdinalIgnoreCase) == true);
    }

    private static JobPostingDetails ReadJobPosting(JsonElement posting)
    {
        string role = ReadString(posting, "title");
        string company = ReadNestedString(posting, "hiringOrganization", "name");
        string location = ReadLocation(posting);
        string workMode = ReadString(posting, "jobLocationType")
            .Equals("TELECOMMUTE", StringComparison.OrdinalIgnoreCase)
                ? "Remote"
                : string.Empty;
        (decimal? amount, string payType) = ReadSalary(posting);
        string description = HtmlToPlainText(ReadString(posting, "description"));
        string salaryText = ReadSalaryText(posting, payType);

        return new JobPostingDetails(role, company, location, workMode, amount, payType, description, salaryText);
    }

    private static string ReadLocation(JsonElement posting)
    {
        if (!posting.TryGetProperty("jobLocation", out JsonElement locations))
        {
            return string.Empty;
        }

        if (locations.ValueKind == JsonValueKind.Array)
        {
            locations = locations.EnumerateArray().FirstOrDefault();
        }

        if (locations.ValueKind != JsonValueKind.Object
            || !locations.TryGetProperty("address", out JsonElement address))
        {
            return string.Empty;
        }

        string[] parts =
        [
            ReadString(address, "addressLocality"),
            ReadString(address, "addressRegion"),
            ReadString(address, "addressCountry")
        ];
        return string.Join(", ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static (decimal? Amount, string PayType) ReadSalary(JsonElement posting)
    {
        if (!posting.TryGetProperty("baseSalary", out JsonElement salary))
        {
            return (null, "Yearly");
        }

        string unit = ReadString(salary, "unitText");
        string payType;
        if (unit.Equals("HOUR", StringComparison.OrdinalIgnoreCase))
        {
            payType = "Hourly";
        }
        else if (unit.Equals("YEAR", StringComparison.OrdinalIgnoreCase)
            || unit.Equals("YEARLY", StringComparison.OrdinalIgnoreCase))
        {
            payType = "Yearly";
        }
        else
        {
            return (null, "Yearly");
        }

        if (!salary.TryGetProperty("value", out JsonElement value))
        {
            return (null, payType);
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (!value.TryGetProperty("value", out JsonElement salaryValue)
                && !value.TryGetProperty("minValue", out salaryValue))
            {
                return (null, payType);
            }

            value = salaryValue;
        }

        string amountText = value.ValueKind == JsonValueKind.Number
            ? value.GetRawText()
            : value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
        return decimal.TryParse(amountText, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal amount)
            ? (amount, payType)
            : (null, payType);
    }

    private static string ReadSalaryText(JsonElement posting, string payType)
    {
        if (!posting.TryGetProperty("baseSalary", out JsonElement salary)
            || !salary.TryGetProperty("value", out JsonElement value)
            || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("minValue", out JsonElement minimumElement)
            || !value.TryGetProperty("maxValue", out JsonElement maximumElement)
            || !TryReadDecimal(minimumElement, out decimal minimum)
            || !TryReadDecimal(maximumElement, out decimal maximum))
        {
            return string.Empty;
        }

        return $"{FormatPayAmount(minimum, payType)}-{FormatPayAmount(maximum, payType)}";
    }

    private static string ExtractApplicationUrl(string html, Uri sourceUrl)
    {
        foreach (Match anchor in AnchorRegex().Matches(html))
        {
            string href = string.Empty;
            string trackingName = string.Empty;
            foreach (Match attribute in MetaAttributeRegex().Matches(anchor.Groups["attributes"].Value))
            {
                string name = attribute.Groups["name"].Value;
                string value = GetAttributeValue(attribute);
                if (name.Equals("href", StringComparison.OrdinalIgnoreCase))
                {
                    href = value;
                }
                else if (name.Equals("data-tracking-control-name", StringComparison.OrdinalIgnoreCase))
                {
                    trackingName = value;
                }
            }

            string linkText = WebUtility.HtmlDecode(
                Regex.Replace(anchor.Groups["body"].Value, @"<[^>]+>", " ")).Trim();
            if (string.IsNullOrWhiteSpace(href)
                || !(linkText.Contains("apply", StringComparison.OrdinalIgnoreCase)
                    || trackingName.Contains("apply", StringComparison.OrdinalIgnoreCase)
                    || href.Contains("apply", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string decodedHref = WebUtility.HtmlDecode(href).Trim();
            if (!Uri.TryCreate(sourceUrl, decodedHref, out Uri? applicationUri)
                || applicationUri.Scheme is not ("https" or "http")
                || !string.IsNullOrEmpty(applicationUri.UserInfo))
            {
                continue;
            }

            if (IsSupportedHost(applicationUri.IdnHost))
            {
                string? redirectTarget = GetExternalRedirectTarget(applicationUri);
                if (!string.IsNullOrWhiteSpace(redirectTarget))
                {
                    return redirectTarget;
                }

                continue;
            }

            return applicationUri.AbsoluteUri;
        }

        return string.Empty;
    }

    private static string? GetExternalRedirectTarget(Uri sourceUrl)
    {
        var query = HttpUtility.ParseQueryString(sourceUrl.Query);
        foreach (string key in new[] { "url", "redirect", "redirectUrl", "target", "applyUrl" })
        {
            string? value = query[key];
            if (Uri.TryCreate(value, UriKind.Absolute, out Uri? target)
                && target.Scheme is "https" or "http"
                && string.IsNullOrEmpty(target.UserInfo)
                && !IsSupportedHost(target.IdnHost))
            {
                return target.AbsoluteUri;
            }
        }

        return null;
    }

    private static string GetAttributeValue(Match attribute) =>
        WebUtility.HtmlDecode(
            attribute.Groups["double"].Success
                ? attribute.Groups["double"].Value
                : attribute.Groups["single"].Success
                    ? attribute.Groups["single"].Value
                    : attribute.Groups["unquoted"].Value);

    private static bool TryReadDecimal(JsonElement value, out decimal amount)
    {
        string amountText = value.ValueKind == JsonValueKind.Number
            ? value.GetRawText()
            : value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
        return decimal.TryParse(amountText, NumberStyles.Number, CultureInfo.InvariantCulture, out amount);
    }

    private static JobPostingDetails ParseTitleMetadata(string html)
    {
        string title = GetMetadata(html, "og:title")
            ?? GetMetadata(html, "twitter:title")
            ?? (TitleRegex().Match(html) is { Success: true } titleMatch
                ? WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim()
                : string.Empty);
        string description = GetMetadata(html, "description")
            ?? GetMetadata(html, "og:description")
            ?? GetMetadata(html, "twitter:description")
            ?? string.Empty;

        string postingTitle = title.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(part =>
                !part.Contains("linkedin", StringComparison.OrdinalIgnoreCase)
                && !part.Contains("handshake", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;

        string role = string.Empty;
        string company = string.Empty;
        string location = string.Empty;
        int atIndex = postingTitle.LastIndexOf(" at ", StringComparison.OrdinalIgnoreCase);
        if (atIndex > 0)
        {
            role = postingTitle[..atIndex].Trim();
            string employerAndLocation = postingTitle[(atIndex + 4)..].Trim();
            int locationSeparator = employerAndLocation.IndexOf('—');
            if (locationSeparator < 0)
            {
                locationSeparator = employerAndLocation.IndexOf(" - ", StringComparison.Ordinal);
            }

            if (locationSeparator >= 0)
            {
                company = employerAndLocation[..locationSeparator].Trim();
                location = employerAndLocation[(locationSeparator + 1)..].Trim(' ', '—', '-');
            }
            else
            {
                company = employerAndLocation;
            }
        }

        Match descriptionMatch = DescriptionJobRegex().Match(description);
        if (descriptionMatch.Success)
        {
            role = FirstNonEmpty(role, descriptionMatch.Groups["role"].Value.Trim());
            company = FirstNonEmpty(company, descriptionMatch.Groups["company"].Value.Trim());
            location = FirstNonEmpty(location, descriptionMatch.Groups["location"].Value.Trim());
        }

        return new JobPostingDetails(role, company, location, string.Empty, null, "Yearly", string.Empty);
    }

    private static string ExtractJobDescription(string html)
    {
        Match descriptionMatch = JobDescriptionRegex().Match(html);
        if (!descriptionMatch.Success)
        {
            return string.Empty;
        }

        return HtmlToPlainText(descriptionMatch.Groups["body"].Value);
    }

    private static string HtmlToPlainText(string html)
    {
        string fragment = Regex.Replace(
            html,
            @"<(script|style)\b[^>]*>.*?</\1\s*>",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        fragment = Regex.Replace(
            fragment,
            @"<br\b[^>]*>|</(?:p|div|li|section|h[1-6])\s*>",
            Environment.NewLine,
            RegexOptions.IgnoreCase);
        string text = WebUtility.HtmlDecode(Regex.Replace(fragment, @"<[^>]+>", " "));
        string[] lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None)
            .Select(line => Regex.Replace(line, @"[ \t]+", " ").Trim())
            .Where(line => line.Length > 0)
            .ToArray();
        return string.Join(Environment.NewLine, lines);
    }

    private static JobPostingDetails ParseDescriptionDetails(string description)
    {
        decimal? payAmount = null;
        string payType = "Yearly";
        string salaryText = string.Empty;
        string[] lines = description.Split(["\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries);
        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            string line = lines[lineIndex];
            bool salaryContext = Regex.IsMatch(
                line,
                @"\b(pay|salary|compensation|target pay|target salary|pay range|salary range|hourly|annual|annually|yearly)\b",
                RegexOptions.IgnoreCase)
                || (lineIndex > 0 && Regex.IsMatch(
                    lines[lineIndex - 1],
                    @"\b(pay|salary|compensation|target pay|target salary|pay range|salary range|hourly|annual|annually|yearly)\b",
                    RegexOptions.IgnoreCase));
            Match rangeMatch = SalaryRangeRegex().Match(line);
            if (rangeMatch.Success
                && ((salaryContext
                        && (line.Contains('$') || rangeMatch.Groups["unit"].Success))
                    || (line.Contains('$') && rangeMatch.Groups["unit"].Success))
                && TryParsePayAmount(
                    rangeMatch.Groups["minimum"].Value + rangeMatch.Groups["minimumScale"].Value,
                    out decimal minimum))
            {
                payAmount = minimum;
                payType = GetPayType(rangeMatch.Groups["unit"].Value);
                string maximumScale = rangeMatch.Groups["maximumScale"].Value;
                if (string.IsNullOrEmpty(maximumScale))
                {
                    maximumScale = rangeMatch.Groups["minimumScale"].Value;
                }

                decimal maximum = TryParsePayAmount(
                        rangeMatch.Groups["maximum"].Value + maximumScale,
                        out decimal parsedMaximum)
                    ? parsedMaximum
                    : minimum;
                salaryText = $"{FormatPayAmount(minimum, payType)}-{FormatPayAmount(maximum, payType)}";
                break;
            }

            if (PayRangeRegex().IsMatch(line))
            {
                continue;
            }

            Match payMatch = ExplicitPayRegex().Match(line);
            if (payMatch.Success
                && (salaryContext || line.Contains('$'))
                && TryParsePayAmount(payMatch.Groups["amount"].Value, out decimal amount))
            {
                payAmount = amount;
                payType = GetPayType(payMatch.Groups["unit"].Value);
                salaryText = FormatPayAmount(amount, payType);
                break;
            }
        }

        Match locationMatch = LabeledLocationRegex().Match(description);
        Match workModeMatch = LabeledWorkModeRegex().Match(description);
        string workMode = workModeMatch.Success
            ? NormalizeWorkMode(workModeMatch.Groups["mode"].Value)
            : string.Empty;

        return new JobPostingDetails(
            string.Empty,
            string.Empty,
            locationMatch.Success ? locationMatch.Groups["location"].Value.Trim() : string.Empty,
            workMode,
            payAmount,
            payType,
            description,
            salaryText);
    }

    private static bool TryParsePayAmount(string value, out decimal amount)
    {
        amount = 0;
        Match match = SalaryAmountRegex().Match(value);
        if (!match.Success
            || !decimal.TryParse(
                match.Groups["amount"].Value.Replace("$", string.Empty).Replace(",", string.Empty).Trim(),
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out amount))
        {
            return false;
        }

        string scale = match.Groups["scale"].Value;
        if (scale.Equals("K", StringComparison.OrdinalIgnoreCase))
        {
            amount *= 1000;
        }
        else if (scale.Equals("M", StringComparison.OrdinalIgnoreCase))
        {
            amount *= 1000000;
        }

        return true;
    }

    private static string GetPayType(string unit) =>
        unit.Contains("hour", StringComparison.OrdinalIgnoreCase)
        || unit.Equals("/hr", StringComparison.OrdinalIgnoreCase)
            ? "Hourly"
            : "Yearly";

    private static string FormatPayAmount(decimal amount, string payType) =>
        amount.ToString(
            payType == "Hourly" ? "C2" : "C0",
            CultureInfo.GetCultureInfo("en-US"));

    public static bool TryParseMinimumPayAmount(string? value, out decimal amount)
    {
        amount = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        Match match = SalaryAmountRegex().Match(value);
        return match.Success && TryParsePayAmount(match.Value, out amount);
    }

    public static JobPostingDetails ParseHandshakeVisiblePage(
        string title,
        string heading,
        string visibleText,
        Uri sourceUrl)
    {
        if (sourceUrl.Scheme != Uri.UriSchemeHttps
            || !IsHandshakeHost(sourceUrl.IdnHost))
        {
            throw new ArgumentException("Only a Handshake page can be parsed.", nameof(sourceUrl));
        }

        string cleanTitle = Regex.Replace(title, @"\s*(?:\||-)\s*Handshake\s*$", string.Empty,
            RegexOptions.IgnoreCase).Trim();
        string cleanHeading = Regex.Replace(heading, @"\s*(?:\||-)\s*Handshake\s*$", string.Empty,
            RegexOptions.IgnoreCase).Trim();
        Match titleMatch = HandshakeTitleRegex().Match(cleanHeading);
        if (!titleMatch.Success)
        {
            titleMatch = HandshakeTitleRegex().Match(cleanTitle);
        }

        string role = IsGenericHandshakeTitle(cleanHeading)
            ? titleMatch.Success ? titleMatch.Groups["role"].Value.Trim() : cleanTitle
            : titleMatch.Success ? titleMatch.Groups["role"].Value.Trim() : cleanHeading;
        if (IsGenericHandshakeTitle(role))
        {
            role = string.Empty;
        }

        string company = titleMatch.Success ? titleMatch.Groups["company"].Value.Trim() : string.Empty;
        string location = string.Empty;

        Match labeledCompany = LabeledCompanyRegex().Match(visibleText);
        if (labeledCompany.Success)
        {
            company = ReadLabeledValue(labeledCompany, visibleText, "company");
        }

        Match labeledLocation = LabeledLocationRegex().Match(visibleText);
        if (labeledLocation.Success)
        {
            location = ReadLabeledValue(labeledLocation, visibleText, "location");
        }
        else if (titleMatch.Success)
        {
            location = titleMatch.Groups["location"].Value.Trim();
        }

        JobPostingDetails parsedText = ParseDescriptionDetails(visibleText);
        return new JobPostingDetails(
            role,
            company,
            FirstNonEmpty(location, parsedText.Location),
            parsedText.WorkMode,
            parsedText.PayAmount,
            parsedText.PayType,
            visibleText.Trim(),
            parsedText.SalaryText);
    }

    public static JobPostingDetails ParseLinkedInVisiblePage(
        string title,
        string heading,
        string visibleText,
        Uri sourceUrl)
    {
        if (sourceUrl.Scheme != Uri.UriSchemeHttps || !IsLinkedInHost(sourceUrl.IdnHost))
        {
            throw new ArgumentException("Only a LinkedIn page can be parsed.", nameof(sourceUrl));
        }

        string cleanTitle = Regex.Replace(title, @"\s*(?:\||-)\s*LinkedIn(?:\s+Jobs)?\s*$", string.Empty,
            RegexOptions.IgnoreCase).Trim();
        string cleanHeading = heading.Trim();
        string role = string.Empty;
        string company = string.Empty;
        string location = string.Empty;
        string[] titleParts = cleanTitle.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        int atIndex = cleanTitle.LastIndexOf(" at ", StringComparison.OrdinalIgnoreCase);
        if (atIndex > 0)
        {
            role = cleanTitle[..atIndex].Trim();
            string employerAndLocation = cleanTitle[(atIndex + 4)..].Trim();
            int locationSeparator = employerAndLocation.IndexOf('—');
            if (locationSeparator < 0)
            {
                locationSeparator = employerAndLocation.IndexOf(" - ", StringComparison.Ordinal);
            }

            if (locationSeparator >= 0)
            {
                company = employerAndLocation[..locationSeparator].Trim();
                location = employerAndLocation[(locationSeparator + 1)..].Trim(' ', '—', '-');
            }
            else
            {
                company = employerAndLocation;
            }
        }
        else if (titleParts.Length > 1)
        {
            role = titleParts[0];
            company = titleParts[1];
        }
        else if (!string.IsNullOrWhiteSpace(cleanTitle)
            && !cleanTitle.Equals("LinkedIn", StringComparison.OrdinalIgnoreCase)
            && !cleanTitle.Equals("Jobs", StringComparison.OrdinalIgnoreCase))
        {
            role = cleanTitle;
        }

        if (!string.IsNullOrWhiteSpace(cleanHeading)
            && !cleanHeading.Equals("LinkedIn", StringComparison.OrdinalIgnoreCase)
            && !cleanHeading.Equals("Jobs", StringComparison.OrdinalIgnoreCase)
            && !cleanHeading.StartsWith("Apply for ", StringComparison.OrdinalIgnoreCase))
        {
            role = cleanHeading;
        }

        JobPostingDetails parsedText = ParseDescriptionDetails(visibleText);
        return new JobPostingDetails(
            role,
            company,
            FirstNonEmpty(location, parsedText.Location),
            parsedText.WorkMode,
            parsedText.PayAmount,
            parsedText.PayType,
            visibleText.Trim(),
            parsedText.SalaryText);
    }

    public static JobPostingDetails FillPostingHeaderDetails(
        JobPostingDetails details,
        string heading,
        string headerContext)
    {
        string[] lines = headerContext
            .Split(["\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Regex.Replace(line, @"\s+", " ").Trim())
            .Where(line => line.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string[] metadataPrefixes =
        [
            "apply", "save", "full-time", "part-time", "contract", "temporary",
            "internship", "remote", "hybrid", "on-site", "posted", "actively recruiting",
            "easy apply", "company:", "employer:", "organization:", "location:"
        ];
        bool IsMetadata(string line) =>
            metadataPrefixes.Any(prefix => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        string company = details.Company;
        if (string.IsNullOrWhiteSpace(company))
        {
            int headingIndex = Array.FindIndex(lines, line =>
                line.Equals(heading.Trim(), StringComparison.OrdinalIgnoreCase));
            IEnumerable<string> followingLines = headingIndex >= 0
                ? lines.Skip(headingIndex + 1)
                : lines;
            company = followingLines.FirstOrDefault(line =>
                line.Length <= 120
                && !IsMetadata(line)
                && !line.Contains(", ", StringComparison.Ordinal)
                && !line.Equals("Handshake", StringComparison.OrdinalIgnoreCase)
                && !line.Equals("LinkedIn", StringComparison.OrdinalIgnoreCase))
                ?? string.Empty;
        }

        string location = details.Location;
        if (string.IsNullOrWhiteSpace(location))
        {
            location = lines.FirstOrDefault(line =>
                line.StartsWith("location:", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(
                    line,
                    @"\b(remote|hybrid|on[- ]site|united states)\b|,\s*[A-Z]{2}\b",
                    RegexOptions.IgnoreCase))
                ?? string.Empty;
            if (location.StartsWith("location:", StringComparison.OrdinalIgnoreCase))
            {
                location = location["location:".Length..].Trim();
            }
        }

        string role = details.Role;
        if (string.IsNullOrWhiteSpace(role)
            && !string.IsNullOrWhiteSpace(heading)
            && !heading.StartsWith("Apply for ", StringComparison.OrdinalIgnoreCase)
            && !heading.Equals("Jobs", StringComparison.OrdinalIgnoreCase)
            && !heading.Equals("Handshake", StringComparison.OrdinalIgnoreCase)
            && !heading.Equals("LinkedIn", StringComparison.OrdinalIgnoreCase))
        {
            role = heading.Trim();
        }

        return details with
        {
            Role = role,
            Company = company,
            Location = location
        };
    }

    private static bool IsGenericHandshakeTitle(string value) =>
        string.IsNullOrWhiteSpace(value)
        || value.Equals("Handshake", StringComparison.OrdinalIgnoreCase)
        || value.Equals("Jobs", StringComparison.OrdinalIgnoreCase)
        || value.Equals("Job details", StringComparison.OrdinalIgnoreCase)
        || value.Equals("Job description", StringComparison.OrdinalIgnoreCase);

    private static string ReadLabeledValue(Match match, string text, string groupName)
    {
        string value = match.Groups[groupName].Value.Trim();
        if (value.Length > 0)
        {
            return value;
        }

        foreach (string line in text[match.Index..].Split(
                     ["\r\n", "\n", "\r"],
                     StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            string nextLine = line.Trim();
            if (nextLine.Length > 0)
            {
                return nextLine;
            }
        }

        return string.Empty;
    }

    private static string NormalizeWorkMode(string mode)
    {
        if (mode.Equals("remote", StringComparison.OrdinalIgnoreCase))
        {
            return "Remote";
        }

        if (mode.Equals("hybrid", StringComparison.OrdinalIgnoreCase))
        {
            return "Hybrid";
        }

        return "On-site";
    }

    private static string? GetMetadata(string html, string key)
    {
        foreach (Match tag in MetaTagRegex().Matches(html))
        {
            string? name = null;
            string? content = null;
            foreach (Match attribute in MetaAttributeRegex().Matches(tag.Value))
            {
                string attributeName = attribute.Groups["name"].Value;
                string attributeValue = attribute.Groups["double"].Success
                    ? attribute.Groups["double"].Value
                    : attribute.Groups["single"].Success
                        ? attribute.Groups["single"].Value
                        : attribute.Groups["unquoted"].Value;
                if (attributeName.Equals("property", StringComparison.OrdinalIgnoreCase)
                    || attributeName.Equals("name", StringComparison.OrdinalIgnoreCase))
                {
                    name = attributeValue;
                }
                else if (attributeName.Equals("content", StringComparison.OrdinalIgnoreCase))
                {
                    content = attributeValue;
                }
            }

            if (name?.Equals(key, StringComparison.OrdinalIgnoreCase) == true && content is not null)
            {
                return WebUtility.HtmlDecode(content).Trim();
            }
        }

        return null;
    }

    private static bool IsSignInPage(string html)
    {
        Match titleMatch = TitleRegex().Match(html);
        if (!titleMatch.Success)
        {
            return false;
        }

        string title = WebUtility.HtmlDecode(titleMatch.Groups[1].Value);
        return (title.Contains("sign in", StringComparison.OrdinalIgnoreCase)
                || title.Contains("log in", StringComparison.OrdinalIgnoreCase)
                || title.Contains("login", StringComparison.OrdinalIgnoreCase))
            && (title.Contains("Handshake", StringComparison.OrdinalIgnoreCase)
                || title.Contains("LinkedIn", StringComparison.OrdinalIgnoreCase));
    }

    private static string FirstNonEmpty(string first, string fallback) =>
        string.IsNullOrWhiteSpace(first) ? fallback : first;

    private static string ReadNestedString(JsonElement element, string parent, string property) =>
        element.TryGetProperty(parent, out JsonElement nested)
            ? ReadString(nested, property)
            : string.Empty;

    private static string ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out JsonElement value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;

    private static bool IsSupportedHost(string hostname) =>
        IsLinkedInHost(hostname)
        || IsHandshakeHost(hostname);

    private static bool IsLinkedInHost(string hostname) =>
        hostname.Equals("linkedin.com", StringComparison.OrdinalIgnoreCase)
        || hostname.EndsWith(".linkedin.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsHandshakeHost(string hostname) =>
        hostname.Equals("handshake.com", StringComparison.OrdinalIgnoreCase)
        || hostname.EndsWith(".handshake.com", StringComparison.OrdinalIgnoreCase)
        || hostname.Equals("joinhandshake.com", StringComparison.OrdinalIgnoreCase)
        || hostname.EndsWith(".joinhandshake.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Redirect
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    [GeneratedRegex(@"<script\b[^>]*type\s*=\s*[""']application/ld\+json[""'][^>]*>(.*?)</script\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex JsonLdScriptRegex();

    [GeneratedRegex(@"<title\b[^>]*>(.*?)</title\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleRegex();

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"<a\b(?<attributes>[^>]*)>(?<body>.*?)</a\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnchorRegex();

    [GeneratedRegex(@"(?<name>[^\s=/>]+)\s*=\s*(?:""(?<double>[^""]*)""|'(?<single>[^']*)'|(?<unquoted>[^\s>]+))",
        RegexOptions.IgnoreCase)]
    private static partial Regex MetaAttributeRegex();

    [GeneratedRegex(@"^Apply for (?<role>.+?) at (?<company>.+?) in (?<location>.+?)\.",
        RegexOptions.IgnoreCase)]
    private static partial Regex DescriptionJobRegex();

    [GeneratedRegex(
        @"<div\b(?=[^>]*\bclass\s*=\s*[""'][^""']*\bshow-more-less-html__markup\b)[^>]*>(?<body>.*?)</div\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex JobDescriptionRegex();

    [GeneratedRegex(
        @"(?<amount>\$?\s*\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?)\s*(?<unit>per\s+hour|/hour|/hr|hr|hourly|per\s+year|/year|/yr|yr|annually|annual|yearly)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitPayRegex();

    [GeneratedRegex(@"(?<amount>\$?\s*\d+(?:,\d{3})*(?:\.\d+)?)\s*(?<scale>[kKmM])?")]
    private static partial Regex SalaryAmountRegex();

    [GeneratedRegex(
        @"(?<minimum>\$?\s*\d+(?:,\d{3})*(?:\.\d{1,2})?)\s*(?<minimumScale>[kKmM])?\s*(?:-|–|—|to)\s*(?<maximum>\$?\s*\d+(?:,\d{3})*(?:\.\d{1,2})?)\s*(?<maximumScale>[kKmM])?\s*(?<unit>per\s+hour|/hour|/hr|hr|hourly|per\s+year|/year|/yr|yr|annually|annual|yearly)?",
        RegexOptions.IgnoreCase)]
    private static partial Regex SalaryRangeRegex();

    [GeneratedRegex(
        @"\$?\s*\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?\s*(?:-|–|—|to)\s*\$?\s*\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?",
        RegexOptions.IgnoreCase)]
    private static partial Regex PayRangeRegex();

    [GeneratedRegex(@"^[ \t]*(?:work[ \t]+)?location[ \t]*:?[ \t]*(?<location>[^\r\n]*)[ \t]*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex LabeledLocationRegex();

    [GeneratedRegex(
        @"^\s*(?:work\s+mode|work\s+arrangement|location\s+type)\s*:\s*(?<mode>remote|hybrid|on[- ]site)\b",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex LabeledWorkModeRegex();

    [GeneratedRegex(
        @"^(?<role>.+?)\s+at\s+(?<company>.+?)(?:\s+[-—]\s+(?<location>.+))?$",
        RegexOptions.IgnoreCase)]
    private static partial Regex HandshakeTitleRegex();

    [GeneratedRegex(@"^[ \t]*(?:company|employer|organization)[ \t]*:?[ \t]*(?<company>[^\r\n]*)[ \t]*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex LabeledCompanyRegex();
}
