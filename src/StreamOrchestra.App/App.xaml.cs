using System.Configuration;
using System.Data;
using System.Windows;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    internal UpdateRestartNotice? UpdateNotice { get; init; }
}

