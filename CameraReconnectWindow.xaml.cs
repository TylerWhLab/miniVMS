using System.Windows;
using VideoMonitor.Models;
using VideoMonitor.Services;

namespace VideoMonitor;

public partial class CameraReconnectWindow : Window
{
    private readonly DatabaseService _database;
    private bool _saving;
    internal CameraReconnectPolicy Policy { get; private set; }

    internal CameraReconnectWindow(DatabaseService database, CameraReconnectPolicy policy)
    {
        InitializeComponent();
        _database = database;
        Policy = policy;
        EnabledBox.IsChecked = policy.Enabled;
        InitialBox.Text = policy.InitialDelaySeconds.ToString();
        MaximumBox.Text = policy.MaxDelaySeconds.ToString();
        AttemptsBox.Text = policy.MaxAttempts.ToString();
        TimeoutBox.Text = policy.ConnectionTimeoutSeconds.ToString();
        ConcurrentBox.Text = policy.MaxConcurrent.ToString();
        Closing += (_, e) => e.Cancel = _saving;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || Owner is MainWindow { IsShuttingDown: true }) return;
        if (!int.TryParse(InitialBox.Text, out int initial) || !int.TryParse(MaximumBox.Text, out int maximum) ||
            !int.TryParse(AttemptsBox.Text, out int attempts) || !int.TryParse(TimeoutBox.Text, out int timeout) ||
            !int.TryParse(ConcurrentBox.Text, out int concurrent))
        {
            MessageBox.Show(this, "모든 숫자 항목에 정수를 입력하세요.");
            return;
        }
        var policy = new CameraReconnectPolicy
        {
            Enabled = EnabledBox.IsChecked == true, InitialDelaySeconds = initial, MaxDelaySeconds = maximum,
            MaxAttempts = attempts, ConnectionTimeoutSeconds = timeout, MaxConcurrent = concurrent
        };
        try { policy.Validate(); }
        catch (ArgumentException ex) { MessageBox.Show(this, ex.Message); return; }
        _saving = true;
        IsEnabled = false;
        try { await _database.SaveReconnectPolicyAsync(policy); }
        catch (Exception)
        {
            MessageBox.Show(this, "자동 재접속 설정을 저장하지 못했습니다. 설정 폴더의 쓰기 권한을 확인하세요.");
            return;
        }
        finally
        {
            _saving = false;
            IsEnabled = true;
            if (Owner is MainWindow { IsShuttingDown: true }) Close();
        }
        if (!IsVisible) return;
        Policy = policy;
        DialogResult = true;
    }
}
