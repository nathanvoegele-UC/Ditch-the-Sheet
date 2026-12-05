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
                    const candidates = Array.from(document.querySelectorAll(
                        'main, [role="main"], article, [data-testid*="job"], [class*="job-description"], [class*="JobDescription"]'
                    )).filter(visible);
                    const score = text => {
                        const words = [
                            "about the job", "job description", "responsibilities",
                            "qualifications", "compensation", "salary", "hourly",
                            "employer", "company", "location", "internship"
                        ];
                        return words.reduce((total, word) =>
                            total + (text.toLowerCase().includes(word) ? 1 : 0), 0);
                    };
                    const bestCandidate = candidates
                        .map(element => ({ text: element.innerText || "", element }))
                        .filter(item => item.text.trim().length > 80)
                        .sort((left, right) => score(right.text) - score(left.text))[0];
                    const mainText = bestCandidate?.text || document.body?.innerText || "";
                    return {
                        title: document.title || "",
                        heading: document.querySelector("h1")?.innerText || "",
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
                        text: mainText.slice(0, {{MaximumVisibleTextLength}})
                    };
                })()
                """;
            string result = await Browser.CoreWebView2.ExecuteScriptAsync(script);
            HandshakePageSnapshot? page = JsonSerializer.Deserialize<HandshakePageSnapshot>(result);
            if (page is null || string.IsNullOrWhiteSpace(page.Text))
            {
                StatusText.Text = "No visible page text was found. Open the job details and try again.";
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
                    page.Text,
                    currentPageUri)
                : JobPostingImporter.ParseHandshakeVisiblePage(
                    page.Title ?? string.Empty,
                    page.Heading ?? string.Empty,
                    page.Text,
                    currentPageUri);
            details = details with { ApplicationUrl = page.ApplicationUrl ?? string.Empty };
            bool looksLikeJob = isLinkedIn
                ? JobPostingImporter.LooksLikeLinkedInJobPosting(page.Heading ?? string.Empty, page.Text, details)
                : JobPostingImporter.LooksLikeHandshakeJobPosting(page.Heading ?? string.Empty, page.Text, details);
            if (!looksLikeJob)
            {
                StatusText.Text =
                    "This page doesn't look like a job posting. Open a specific LinkedIn or Handshake job and try again.";
                return;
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
        string? Url,
        string? ApplicationUrl,
        string? Text);
}
