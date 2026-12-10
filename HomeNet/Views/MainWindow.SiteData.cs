using System.Net;
using System.Windows;
using System.Windows.Controls;
using HomeNet.Networking;
using HomeNet.Scripting.Web;

namespace HomeNet.Views
{
    // "Clear site data": forget every cookie, localStorage and sessionStorage, then reload the active tab so
    // the page starts over like on a first visit. HomeNet keeps no HTTP disk cache, so this is everything a
    // site can remember about you.
    public partial class MainWindow
    {
        private void ClearSiteData_Click(object sender, RoutedEventArgs e) => ClearSiteData();

        private void ClearSiteData()
        {
            // CookieContainer has no Clear(); an expired cookie is never sent again and is dropped on the next lookup
            CookieCollection cookies = SharedHttp.Cookies.GetAllCookies();
            foreach (Cookie cookie in cookies) cookie.Expired = true;

            int sites = StorageStore.ClearAll();
            foreach (object item in browserTabControl.Items)
            {
                if (item is TabItem tabItem && tabItem.Tag is BrowserTabState state) state.SessionStorage.ClearAll();
            }

            ReloadActiveTab();
            MessageBox.Show(this,
                $"Cleared {cookies.Count} cookie(s) and the stored data of {sites} site(s).",
                "Clear site data", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
