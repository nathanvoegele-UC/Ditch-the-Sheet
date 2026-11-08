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

    internal void LoadHandshakeImport(string url, JobPostingDetails details)
    {
        JobUrlInput.Text = url;
        JobDescriptionInput.Text = details.Description;
        CompanyInput.Text = details.Company;
        RoleInput.Text = details.Role;
        LocationInput.Text = details.Location;

        if (!string.IsNullOrWhiteSpace(details.WorkMode))
        {
            WorkModeInput.SelectedItem = details.WorkMode;
        }

        if (details.PayAmount is decimal payAmount)
        {
            PayTypeInput.SelectedItem = details.PayType;
            PayAmountInput.Text = payAmount.ToString(CultureInfo.InvariantCulture);
        }

        FetchStatusText.Text =
            "Imported visible Handshake details. Review and correct fields before saving.";
    }

    private void PayTypeInput_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        PayAmountLabel.Text = PayTypeInput.SelectedItem as string == "Hourly"
            ? "Hourly rate (USD)"
            : "Yearly salary (USD)";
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

            if (details.PayAmount is decimal payAmount)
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
            string payText = PayAmountInput.Text.Trim().Replace(",", string.Empty).Replace("$", string.Empty);
            if (!decimal.TryParse(payText, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsedPay)
                || parsedPay < 0)
            {
                MessageBox.Show("Enter a valid non-negative pay amount, such as 65000 or 24.50.",
                    "Invalid pay amount", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            payAmount = parsedPay;
        }

        Application = new JobApplication
        {
            Company = company,
            Role = role,
            JobUrl = JobUrlInput.Text.Trim(),
            JobDescription = JobDescriptionInput.Text.Trim(),
            Location = LocationInput.Text.Trim(),
            WorkMode = WorkModeInput.SelectedItem as string ?? string.Empty,
            PayAmount = payAmount,
            PayType = PayTypeInput.SelectedItem as string ?? "Yearly",
            DateApplied = DateAppliedInput.SelectedDate,
            Status = StatusInput.SelectedItem as string ?? "Applied",
            InterviewDate = InterviewDateInput.SelectedDate
        };
        DialogResult = true;
    }
}
