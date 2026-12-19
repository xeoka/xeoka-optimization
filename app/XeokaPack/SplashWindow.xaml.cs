using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using XeokaPack.Core;

namespace XeokaPack;

/// <summary>Заставка на всю рабочую область: закрывает окно, пока меню грузится и отрисовывается целиком.</summary>
public partial class SplashWindow : Window
{
    double _target, _shown;
    readonly DispatcherTimer _timer;

    public SplashWindow()
    {
        InitializeComponent();
        var wa = SystemParameters.WorkArea;
        Left = wa.Left; Top = wa.Top; Width = wa.Width; Height = wa.Height;
        Status.Text = Loc.L("Запуск", "Starting");
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) =>
        {
            _shown += (_target - _shown) * 0.12;
            if (Math.Abs(_target - _shown) < 0.05) _shown = _target;
            Fill.Width = Math.Max(0, Bar.ActualWidth * _shown / 100.0);
        };
        _timer.Start();
    }

    /// <summary>Прогресс только растёт, текст меняется по ходу.</summary>
    public void Set(double percent, string? text = null)
    {
        if (percent > _target) _target = Math.Min(100, percent);
        if (!string.IsNullOrEmpty(text)) Status.Text = text;
    }

    bool _closing;
    public void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        Set(100);
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(280));
        a.Completed += (_, _) => { _timer.Stop(); Close(); };
        BeginAnimation(OpacityProperty, a);
    }
}
