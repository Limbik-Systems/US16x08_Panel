using System;

namespace US16x08_AbletonPanel.Models;

/// <summary>
/// One Windows per-application audio source (a WASAPI session). Volume is 0..100 for the UI slider;
/// the service works in 0..1. Peak is 0..1 linear for the meter. Changes the user makes raise the
/// *ByUser callbacks (so the ViewModel can push them to Windows); refreshing from Windows uses
/// SetFromWindows, which suppresses those callbacks to avoid a feedback loop.
/// </summary>
public sealed class AudioSourceModel : ObservableObject
{
    public string Id { get; }

    public AudioSourceModel(string id, string appName)
    {
        Id = id;
        _appName = appName;
    }

    private string _appName;
    public string AppName
    {
        get => _appName;
        set => SetProperty(ref _appName, value);
    }

    private double _volume = 100.0;   // 0..100
    public double Volume
    {
        get => _volume;
        set
        {
            if (SetProperty(ref _volume, Math.Clamp(value, 0.0, 100.0)) && !_suppress)
                VolumeChangedByUser?.Invoke(this);
        }
    }

    private bool _isMuted;
    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value) && !_suppress)
                MuteChangedByUser?.Invoke(this);
        }
    }

    private double _peakLevelLinear;   // 0..1 (overall)
    public double PeakLevelLinear
    {
        get => _peakLevelLinear;
        set => SetProperty(ref _peakLevelLinear, value);
    }

    private double _peakLeftLinear;    // 0..1 (left channel)
    public double PeakLeftLinear
    {
        get => _peakLeftLinear;
        set => SetProperty(ref _peakLeftLinear, value);
    }

    private double _peakRightLinear;   // 0..1 (right channel)
    public double PeakRightLinear
    {
        get => _peakRightLinear;
        set => SetProperty(ref _peakRightLinear, value);
    }

    private double _pan;   // -20 (L) .. 0 (C) .. +20 (R), matching the hardware pan knob
    public double Pan
    {
        get => _pan;
        set
        {
            if (SetProperty(ref _pan, Math.Clamp(value, -20.0, 20.0)))
            {
                OnPropertyChanged(nameof(PanDisplay));
                if (!_suppress) PanChangedByUser?.Invoke(this);
            }
        }
    }

    public string PanDisplay
    {
        get
        {
            int p = (int)Math.Round(_pan);
            return p == 0 ? "C" : (p < 0 ? $"L{-p}" : $"R{p}");
        }
    }

    public Action<AudioSourceModel>? VolumeChangedByUser;
    public Action<AudioSourceModel>? MuteChangedByUser;
    public Action<AudioSourceModel>? PanChangedByUser;

    private bool _suppress;

    /// <summary>Update from the Windows session without echoing back to Windows.</summary>
    public void SetFromWindows(double volume0to100, bool muted, double pan)
    {
        _suppress = true;
        Volume = volume0to100;
        IsMuted = muted;
        Pan = pan;
        _suppress = false;
    }
}
