using Microsoft.Web.WebView2.Core;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TestingCsharpGUI;

public partial class HandshakeView : UserControl
{
    private const string HandshakeLoginUrl = "https://uc.joinhandshake.com/login";
    private const int MaximumVisibleTextLength = 40000;
    private static readonly JsonSerializerOptions PageSnapshotJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
    private bool _initialized;
    private Task? _initializationTask;

    public event Action<JobApplication>? ApplicationSaveRequested;

    public HandshakeView()
    {
        InitializeComponent();
    }

    public async Task OpenAsync()
    {
        if (_initialized)
        {
            return;
        }

        Task initializationTask = _initializationTask ??= InitializeBrowserAsync();
        await initializationTask;
        if (!_initialized)
        {
            _initializationTask = null;
        }
    }

    private async Task InitializeBrowserAsync()
    {
        try
        {
            string userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TestingCsharpGUI",
                "HandshakeWebView2");
            Directory.CreateDirectory(userDataFolder);

            CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder,
                options: null);
            await Browser.EnsureCoreWebView2Async(environment);

            Browser.CoreWebView2.NavigationStarting += Browser_NavigationStarting;
            Browser.CoreWebView2.NavigationCompleted += Browser_NavigationCompleted;
            Browser.CoreWebView2.NewWindowRequested += Browser_NewWindowRequested;
            _initialized = true;
            Browser.CoreWebView2.Navigate(HandshakeLoginUrl);
        }
        catch (Exception exception) when (
            exception is WebView2RuntimeNotFoundException or COMException or IOException or
                UnauthorizedAccessException or InvalidOperationException)
        {
            StatusText.Text =
                $"The embedded browser could not start: {exception.Message} " +
                "Install or update the Microsoft Edge WebView2 Runtime, then try again.";
        }
    }

    private void Browser_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps)
        {
            e.Cancel = true;
            StatusText.Text = "For safety, this browser only opens HTTPS pages.";
            ImportButton.IsEnabled = false;
            return;
        }

        AddressInput.Text = uri.AbsoluteUri;
        ImportButton.IsEnabled = false;
    }

    private void Browser_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!Uri.TryCreate(Browser.Source?.AbsoluteUri, UriKind.Absolute, out Uri? uri))
        {
            ImportButton.IsEnabled = false;
            return;
        }

        AddressInput.Text = uri.AbsoluteUri;
        ImportButton.IsEnabled = IsSupportedPostingPage(uri);
        StatusText.Text = ImportButton.IsEnabled
            ? "Browse LinkedIn or Handshake here. Open a job posting, then choose Parse this job."
            : e.IsSuccess
                ? "This page is outside LinkedIn and Handshake. Navigate to a posting on either site to import."
                : "Page navigation failed. Check your connection or try again.";
    }

    private void Browser_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri? uri)
            && uri.Scheme == Uri.UriSchemeHttps)
        {
            Browser.CoreWebView2.Navigate(uri.AbsoluteUri);
        }
        else
        {
            StatusText.Text = "Blocked a new window that did not use HTTPS.";
        }
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized && Browser.CoreWebView2.CanGoBack)
        {
            Browser.CoreWebView2.GoBack();
        }
    }

    private void ForwardButton_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized && Browser.CoreWebView2.CanGoForward)
        {
            Browser.CoreWebView2.GoForward();
        }
    }

    private void ReloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized)
        {
            Browser.CoreWebView2.Reload();
        }
    }

    private async void GoButton_Click(object sender, RoutedEventArgs e) => await NavigateToAddressAsync();

    private async void AddressInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await NavigateToAddressAsync();
        }
    }

    private async Task NavigateToAddressAsync()
    {
        string value = AddressInput.Text.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            StatusText.Text = "Enter a valid HTTPS address.";
            return;
        }

        await OpenAsync();

        if (_initialized)
        {
            Browser.CoreWebView2.Navigate(uri.AbsoluteUri);
        }
    }

    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized
            || !Uri.TryCreate(Browser.Source?.AbsoluteUri, UriKind.Absolute, out Uri? pageUri)
            || !IsSupportedPostingPage(pageUri))
        {
            StatusText.Text = "Navigate to a LinkedIn or Handshake job posting before importing.";
            ImportButton.IsEnabled = false;
            return;
        }

        ImportButton.IsEnabled = false;
        StatusText.Text = "Reading visible job details...";
        try
        {
            string script = $$"""
                (() => {
                    const visible = element =>
                        element instanceof HTMLElement &&
                        element.getClientRects().length > 0 &&
                        getComputedStyle(element).visibility !== "hidden";
                    const firstVisibleText = (selectors, root = document) => {
                        for (const selector of selectors) {
                            const element = Array.from(root.querySelectorAll(selector)).find(visible);
                            const text = element?.innerText?.trim() || "";
                            if (text && text.length < 300) return text;
                        }
                        return "";
                    };
                    const main = document.querySelector("main, [role='main']") || document.body;
                    const mainText = (main.innerText || "").trim();
                    const headingElement = Array.from(
                        main.querySelectorAll("h1, [role='heading']")
                    ).find(visible) || Array.from(document.querySelectorAll("h1, [role='heading']"))
                        .find(visible);
                    const heading = headingElement?.innerText?.trim() || "";
                    const clipAfterJobSection = text => {
                        const lines = text.split(/\r?\n/);
                        const endIndex = lines.findIndex(line =>
                            /^\s*(about the company|about us|company overview|company information|benefits|job activity|application process|equal opportunity employer|similar jobs|recommended jobs|related jobs|people also viewed|more jobs like this|meet the team)\b/i
                                .test(line));
                        return (endIndex >= 0 ? lines.slice(0, endIndex) : lines)
                            .join("\n")
                            .trim();
                    };
                    const descriptionFromSectionHeading = text => {
                        const lines = text.split(/\r?\n/);
                        const startIndex = lines.findIndex(line =>
                            /^\s*(about the job|job description|job overview)\s*$/i.test(line));
                        if (startIndex < 0) return "";
                        const sectionText = clipAfterJobSection(lines.slice(startIndex + 1).join("\n"));
                        const sectionEndIndex = lines.slice(startIndex + 1).findIndex(line =>
                            /^\s*(about the company|about us|company overview|company information|benefits|job activity|application process|equal opportunity employer|similar jobs|recommended jobs|related jobs|people also viewed|more jobs like this|meet the team)\b/i
                                .test(line));
                        return sectionEndIndex >= 0
                            ? sectionText.slice(0, {{MaximumVisibleTextLength}})
                            : "";
                    };
                    const firstVisibleSectionText = selectors => {
                        for (const selector of selectors) {
                            const element = Array.from(document.querySelectorAll(selector))
                                .find(candidate => visible(candidate) && (candidate.innerText || "").trim().length > 40);
                            if (element) {
                                const boundedText = clipAfterJobSection(element.innerText.trim());
                                if (boundedText.length > 40) return boundedText;
                            }
                        }
                        return "";
                    };
                    const descriptionHeading = Array.from(
                        main.querySelectorAll("h1, h2, h3, h4, [role='heading']")
                    ).find(element => visible(element) &&
                        /^\s*(about the job|job description|job overview)\s*$/i.test(
                            (element.innerText || "").trim()
                        ));
                    const headingLevel = element => {
                        const ariaLevel = Number(element.getAttribute("aria-level"));
                        if (Number.isInteger(ariaLevel) && ariaLevel > 0) return ariaLevel;
                        const match = element.tagName.match(/^H([1-6])$/i);
                        return match ? Number(match[1]) : 6;
                    };
                    const descriptionFromDomSection = () => {
                        if (!descriptionHeading) return "";
                        const level = headingLevel(descriptionHeading);
                        const nextSectionHeading = Array.from(
                            main.querySelectorAll("h1, h2, h3, h4, h5, h6, [role='heading']")
                        ).find(element => visible(element)
                            && element !== descriptionHeading
                            && headingLevel(element) <= level
                            && Boolean(descriptionHeading.compareDocumentPosition(element)
                                & Node.DOCUMENT_POSITION_FOLLOWING));
                        if (!nextSectionHeading) return "";

                        const range = document.createRange();
                        range.setStartAfter(descriptionHeading);
                        range.setEndBefore(nextSectionHeading);
                        const wrapper = document.createElement("div");
                        wrapper.appendChild(range.cloneContents());
                        return clipAfterJobSection(wrapper.innerText || "")
                            .slice(0, {{MaximumVisibleTextLength}});
                    };
                    const host = location.hostname.toLowerCase();
                    const isLinkedIn = host === "linkedin.com" || host.endsWith(".linkedin.com");
                    let descriptionText = descriptionFromDomSection();
                    if (!descriptionText) {
                        descriptionText = isLinkedIn
                            ? firstVisibleSectionText([
                            ".show-more-less-html__markup",
                            ".jobs-description__content",
                            ".jobs-description-content__text",
                            ".jobs-box__html-content",
                            "[data-testid='job-description']",
                            "[data-testid*='description']",
                            "[class*='job-description']",
                            "[class*='JobDescription']"
                            ])
                            : firstVisibleSectionText([
                            "[data-testid='job-description']",
                            "[data-testid*='description']",
                            "[class*='job-description']",
                            "[class*='JobDescription']"
                            ]);
                    }
                    if (!descriptionText && descriptionHeading) {
                        const boundedText = descriptionFromSectionHeading(mainText);
                        if (boundedText.length > 40) descriptionText = boundedText;
                    }
                    let headerContext = "";
                    let headerContainer = headingElement;
                    let headerRoot = main;
                    while (headerContainer && headerContainer !== main) {
                        const text = headerContainer.innerText?.trim() || "";
                        if (text.includes(heading) && text.length > heading.length && text.length < 1400) {
                            headerContext = text;
                            headerRoot = headerContainer;
                            if (text.split(/\r?\n/).filter(line => line.trim()).length >= 2) break;
                        }
                        headerContainer = headerContainer.parentElement;
                    }
                    if (!headerContext && heading) {
                        const headingIndex = mainText.indexOf(heading);
                        if (headingIndex >= 0) {
                            headerContext = mainText.slice(headingIndex, headingIndex + 1400);
                        }
                    }
                    const documentTitle = document.title?.trim() || "";
                    const openGraphTitle =
                        document.querySelector('meta[property="og:title"]')?.content?.trim() || "";
                    const title = /^(linkedin|handshake)( jobs)?$/i.test(documentTitle)
                        ? openGraphTitle || documentTitle
                        : documentTitle || openGraphTitle;
                    return {
                        title,
                        heading,
                        headerContext,
                        company: firstVisibleText([
                            '.topcard__org-name-link',
                            '.top-card-layout__card a[href*="/company/"]',
                            '[data-tracking-control-name*="org-name"]',
                            '[data-testid="employer-name"]',
                            '[data-testid="company-name"]',
                            'a[href*="/employers/"]',
                            'a[href*="/company/"]',
                            '[class*="company-name"]',
                            '[class*="employer-name"]'
                        ], headerRoot),
                        location: firstVisibleText([
                            '.topcard__flavor--bullet',
                            '[data-testid="job-location"]',
                            '[data-testid="location"]',
                            '.top-card-layout__second-subline',
                            '[class*="job-location"]'
                        ], headerRoot),
                        url: location.href,
                        applicationUrl: Array.from(document.querySelectorAll("a[href]"))
                            .filter(anchor => anchor instanceof HTMLElement &&
                                anchor.getClientRects().length > 0 &&
                                /apply/i.test((anchor.innerText || "") + " " + anchor.href))
                            .map(anchor => anchor.href)
                            .find(href => {
                                try {
                                    const host = new URL(href).hostname.toLowerCase();
                                    return /^https?:/i.test(href) &&
                                        !host.endsWith("linkedin.com") &&
                                        !host.endsWith("handshake.com");
                                } catch {
                                    return false;
                                }
                            }) || "",
                        text: descriptionText.slice(0, {{MaximumVisibleTextLength}})
                    };
                })()
                """;
            string result = await Browser.CoreWebView2.ExecuteScriptAsync(script);
            HandshakePageSnapshot? page =
                JsonSerializer.Deserialize<HandshakePageSnapshot>(result, PageSnapshotJsonOptions);
            if (page is null
                || (string.IsNullOrWhiteSpace(page.Text)
                    && string.IsNullOrWhiteSpace(page.Heading)
                    && string.IsNullOrWhiteSpace(page.Title)))
            {
                string pageTitle = page?.Title ?? "Unknown page";
                int textLength = page?.Text?.Length ?? 0;
                StatusText.Text =
                    $"The browser returned no posting details (page: {pageTitle}; description characters: {textLength}). " +
                    "Wait for the job details to load, then try again.";
                return;
            }

            Uri currentPageUri = Uri.TryCreate(page.Url, UriKind.Absolute, out Uri? capturedUri)
                && IsSupportedPostingPage(capturedUri)
                    ? capturedUri
                    : pageUri;
            bool isLinkedIn = IsLinkedInPage(currentPageUri);
            JobPostingDetails details = isLinkedIn
                ? JobPostingImporter.ParseLinkedInVisiblePage(
                    page.Title ?? string.Empty,
                    page.Heading ?? string.Empty,
                    page.Text ?? string.Empty,
                    currentPageUri)
                : JobPostingImporter.ParseHandshakeVisiblePage(
                    page.Title ?? string.Empty,
                    page.Heading ?? string.Empty,
                    page.Text ?? string.Empty,
                    currentPageUri);
            details = details with { ApplicationUrl = page.ApplicationUrl ?? string.Empty };
            if (!string.IsNullOrWhiteSpace(page.Company))
            {
                details = details with { Company = page.Company.Trim() };
            }

            if (!string.IsNullOrWhiteSpace(page.Location))
            {
                details = details with { Location = page.Location.Trim() };
            }
            if (!string.IsNullOrWhiteSpace(page.HeaderContext))
            {
                details = JobPostingImporter.FillPostingHeaderDetails(
                    details,
                    page.Heading ?? string.Empty,
                    page.HeaderContext);
            }

            var editor = new JobEditorWindow { Owner = Window.GetWindow(this) };
            editor.LoadVisiblePageImport(currentPageUri.AbsoluteUri, details);
            if (editor.ShowDialog() == true && editor.Application is JobApplication job)
            {
                ApplicationSaveRequested?.Invoke(job);
                StatusText.Text = "The reviewed job was added to your workspace.";
            }
            else
            {
                StatusText.Text = "Import canceled. The posting remains open.";
            }
        }
        catch (Exception exception) when (
            exception is COMException or JsonException or InvalidOperationException)
        {
            StatusText.Text = $"Could not read the visible job details: {exception.Message}";
        }
        finally
        {
            ImportButton.IsEnabled = _initialized
                && Uri.TryCreate(Browser.Source?.AbsoluteUri, UriKind.Absolute, out Uri? currentUri)
                && IsSupportedPostingPage(currentUri);
        }
    }

    private async void ClearSessionButton_Click(object sender, RoutedEventArgs e)
    {
        await OpenAsync();
        if (!_initialized)
        {
            return;
        }

        if (MessageBox.Show(
                "Clear this app's LinkedIn and Handshake sign-in and site data? You will need to sign in again.",
                "Clear browser session",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await Browser.CoreWebView2.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.AllSite);
            Browser.CoreWebView2.Navigate(HandshakeLoginUrl);
            StatusText.Text = "LinkedIn and Handshake site data cleared.";
        }
        catch (Exception exception) when (
            exception is COMException or InvalidOperationException)
        {
            StatusText.Text = $"Could not clear browser site data: {exception.Message}";
        }
    }

    private static bool IsSupportedPostingPage(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps
        && (IsLinkedInPage(uri)
            || uri.IdnHost.Equals("joinhandshake.com", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".joinhandshake.com", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.Equals("handshake.com", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".handshake.com", StringComparison.OrdinalIgnoreCase));

    private static bool IsLinkedInPage(Uri uri) =>
        uri.IdnHost.Equals("linkedin.com", StringComparison.OrdinalIgnoreCase)
        || uri.IdnHost.EndsWith(".linkedin.com", StringComparison.OrdinalIgnoreCase);

    private sealed record HandshakePageSnapshot(
        string? Title,
        string? Heading,
        string? HeaderContext,
        string? Company,
        string? Location,
        string? Url,
        string? ApplicationUrl,
        string? Text);
}
