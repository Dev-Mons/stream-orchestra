using System;
using StreamOrchestra.App.Services;
using Velopack;

namespace StreamOrchestra.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 구버전(v0.26.0~v0.26.1)에서 자동 업데이트 재시작 시 상속될 수 있는
        // WebView2 전역 배경색 환경 변수(ff09090b)를 시작 직후 제거한다.
        Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", null);

        var notice = new UpdateRestartNotice();
        try
        {
            VelopackApp.Build()
                .OnRestarted(version => notice.MarkRestarted(version.ToString()))
                .Run();
        }
        catch
        {
            // Velopack 부트스트랩 실패는 무시하고 일반 시작 진행
        }

        var app = new App { UpdateNotice = notice };
        app.InitializeComponent();
        return app.Run();
    }
}
