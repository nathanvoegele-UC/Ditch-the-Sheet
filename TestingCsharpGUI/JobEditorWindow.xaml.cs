using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;

namespace TestingCsharpGUI;

public partial class JobEditorWindow : Window
{
    public JobApplication? Application { get; private set; }

    public JobEditorWindow()
    {
        InitializeComponent();
        WorkModeInput.ItemsSource = new[] { "On-site", "Hybrid", "Remote" };
        WorkModeInput.SelectedIndex = 0;
        StatusInput.ItemsSource = MainWindow.ApplicationStatusOptions;
        StatusInput.SelectedItem = "Applied";
        PayTypeInput.ItemsSource = new[] { "Yearly", "Hourly" };
        PayTypeInput.SelectedItem = "Yearly";
        DateAppliedInput.SelectedDate = DateTime.Today;
    }

    internal void LoadVisiblePageImport(string url, JobPostingDetails details)
    {
        JobUrlInput.Text = url;
        ApplicationUrlInput.Text = details.ApplicationUrl;
        JobDescriptionInput.Text = details.Description;
        CompanyInput.Text = details.Company;
        RoleInput.Text = details.Role;
        LocationInput.Text = details.Location;

        if (!string.IsNullOrWhiteSpace(details.WorkMode))
        {
            WorkModeInput.SelectedItem = details.WorkMode;
        }

        if (!string.IsNullOrWhiteSpace(details.SalaryText))
        {
            PayTypeInput.SelectedItem = details.PayType;
            PayAmountInput.Text = details.SalaryText;
        }
        else if (details.PayAmount is decimal payAmount)
        {
            PayTypeInput.SelectedItem = details.PayType;
            PayAmountInput.Text = payAmount.ToString(CultureInfo.InvariantCulture);
        }

        var capturedFields = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrWhiteSpace(details.Role)) capturedFields.Add("role");
        if (!string.IsNullOrWhiteSpace(details.Company)) capturedFields.Add("company");
        if (!string.IsNullOrWhiteSpace(details.Location)) capturedFields.Add("location");
        if (!string.IsNullOrWhiteSpace(details.Description)) capturedFields.Add("description");
        if (!string.IsNullOrWhiteSpace(details.SalaryText) || details.PayAmount is not null)
        {
            capturedFields.Add("pay");
        }

        FetchStatusText.Text = capturedFields.Count > 0
            ? $"Captured: {string.Join(", ", capturedFields)}. Verify the details and fill any missing fields before saving."
            : "No job details were captured from the visible page. The job link is saved; enter the remaining fields manually.";
    }

    private void PayTypeInput_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        PayAmountLabel.Text = PayTypeInput.SelectedItem as string == "Hourly"
            ? "Hourly rate or range (USD)"
            : "Salary or range (USD)";
    }

    private async void FetchDetails_Click(object sender, RoutedEventArgs e)
    {
        if (!JobPostingImporter.TryValidateUrl(JobUrlInput.Text, out Uri? jobUrl) || jobUrl is null)
        {
            MessageBox.Show(
                "Enter a valid LinkedIn or Handshake job posting URL that starts with https://.",
                "Invalid job posting URL",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        FetchDetailsButton.IsEnabled = false;
        FetchStatusText.Text = "Fetching publicly available job details...";
        try
        {
            JobPostingDetails details = await JobPostingImporter.FetchAsync(jobUrl);
            bool foundDetails = false;

            if (!string.IsNullOrWhiteSpace(details.Description))
            {
                JobDescriptionInput.Text = details.Description;
                foundDetails = true;
            }

            if (!string.IsNullOrWhiteSpace(details.ApplicationUrl))
            {
                ApplicationUrlInput.Text = details.ApplicationUrl;
                foundDetails = true;
            }

            if (!string.IsNullOrWhiteSpace(details.Company))
            {
                CompanyInput.Text = details.Company;
                foundDetails = true;
            }

            if (!string.IsNullOrWhiteSpace(details.Role))
            {
                RoleInput.Text = details.Role;
                foundDetails = true;
            }

            if (!string.IsNullOrWhiteSpace(details.Location))
            {
                LocationInput.Text = details.Location;
                foundDetails = true;
            }

            if (!string.IsNullOrWhiteSpace(details.WorkMode))
            {
                WorkModeInput.SelectedItem = details.WorkMode;
                foundDetails = true;
            }

            if (!string.IsNullOrWhiteSpace(details.SalaryText))
            {
                PayTypeInput.SelectedItem = details.PayType;
                PayAmountInput.Text = details.SalaryText;
                foundDetails = true;
            }
            else if (details.PayAmount is decimal payAmount)
            {
                PayTypeInput.SelectedItem = details.PayType;
                PayAmountInput.Text = payAmount.ToString(CultureInfo.InvariantCulture);
                foundDetails = true;
            }

            FetchStatusText.Text = foundDetails
                ? "Review the imported fields and correct anything that is missing or inaccurate."
                : "The page loaded, but no job details could be identified. Fill in the fields manually.";
        }
        catch (Exception exception) when (
            exception is ArgumentException or HttpRequestException or IOException or InvalidOperationException or
                TaskCanceledException or FormatException)
        {
            FetchStatusText.Text = $"Could not fetch job details: {exception.Message}";
        }
        finally
        {
            FetchDetailsButton.IsEnabled = true;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string company = CompanyInput.Text.Trim();
        string role = RoleInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(company) || string.IsNullOrWhiteSpace(role))
        {
            MessageBox.Show("Enter both a company and a role.", "Required information",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        decimal? payAmount = null;
        if (!string.IsNullOrWhiteSpace(PayAmountInput.Text))
        {
            if (!JobPostingImporter.TryParseMinimumPayAmount(PayAmountInput.Text, out decimal parsedPay)
                || parsedPay < 0)
            {
                MessageBox.Show(
                    "Enter a valid non-negative salary amount or range, such as 65000 or $75K-$85K.",
                    "Invalid salary",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            payAmount = parsedPay;
        }

        Application = new JobApplication
        {
            Company = company,
            Role = role,
            JobUrl = JobUrlInput.Text.Trim(),
            ApplicationUrl = ApplicationUrlInput.Text.Trim(),
            JobDescription = JobDescriptionInput.Text.Trim(),
            Location = LocationInput.Text.Trim(),
            WorkMode = WorkModeInput.SelectedItem as string ?? string.Empty,
            PayAmount = payAmount,
            SalaryText = PayAmountInput.Text.Trim(),
            PayType = PayTypeInput.SelectedItem as string ?? "Yearly",
            DateApplied = DateAppliedInput.SelectedDate,
            Status = StatusInput.SelectedItem as string ?? "Applied",
            InterviewDate = InterviewDateInput.SelectedDate
        };
        DialogResult = true;
    }
}
