using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using TopBar.Helpers;
using TopBar.Services;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace TopBar.Views
{
    public partial class CityInputWindow : Window
    {
        private IntPtr _hwnd;
        public GeocodingResult? SelectedCity { get; private set; }

        public CityInputWindow(string? currentCity)
        {
            InitializeComponent();
            QueryBox.Text = currentCity ?? string.Empty;
            SourceInitialized += (_, _) => _hwnd = WindowHelper.ConfigureToolWindow(this);
            Loaded += (_, _) =>
            {
                QueryBox.Focus();
                QueryBox.SelectAll();
            };
            Closed += (_, _) => WindowHelper.UnregisterInternalWindow(_hwnd);
        }

        private async void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            await DoSearchAsync();
        }

        private async void QueryBox_KeyDown(object sender, WpfKeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                await DoSearchAsync();
            }
            else if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
            }
        }

        private async Task DoSearchAsync()
        {
            string query = QueryBox.Text;
            if (string.IsNullOrWhiteSpace(query)) return;

            try
            {
                List<GeocodingResult> results = await WeatherService.SearchCityAsync(query);
                ResultList.ItemsSource = results;
                if (results.Count > 0)
                {
                    ResultList.SelectedIndex = 0;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi tìm thành phố: {ex.Message}");
            }
        }

        private void ResultList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ConfirmSelection();
        }

        private void SelectButton_Click(object sender, RoutedEventArgs e)
        {
            ConfirmSelection();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void ConfirmSelection()
        {
            if (ResultList.SelectedItem is GeocodingResult city)
            {
                SelectedCity = city;
                DialogResult = true;
                Close();
            }
        }
    }
}
