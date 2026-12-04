using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using NAudio.CoreAudioApi;

namespace MeetingMinutesAssistant;

public partial class MainWindow
{
    private const string DeviceListError = "Windows 音频设备列表无法读取。请检查设备连接和音频服务。";
    private string _defaultPlaybackName = AudioRecorder.DefaultDeviceLabel;
    private string _defaultMicrophoneName = AudioRecorder.DefaultDeviceLabel;
    private int _defaultDeviceLookup;
    private bool _loadingDeviceChoices;

    private void InitializeDeviceChoices()
    {
        AudioDeviceOption[] defaults = [new(AudioRecorder.DefaultDeviceLabel, null)];
        FillDeviceChoices(PlaybackDevice, defaults);
        FillDeviceChoices(MicrophoneDevice, defaults);
    }

    private async void OnDevicesExpanded(object sender, RoutedEventArgs e)
    {
        if (e.Source != DeviceExpander || _phase != Phase.Draft || _loadingDeviceChoices)
            return;

        _loadingDeviceChoices = true;
        _ = RefreshDefaultDevicesAsync();
        try
        {
            var options = await Task.Run(() =>
                (Playback: AudioRecorder.ListDevices(DataFlow.Render), Microphone: AudioRecorder.ListDevices(DataFlow.Capture)));
            if (_windowClosed || _phase != Phase.Draft || !DeviceExpander.IsExpanded)
                return;

            FillDeviceChoices(PlaybackDevice, options.Playback);
            FillDeviceChoices(MicrophoneDevice, options.Microphone);
            if (_error == DeviceListError)
            {
                _error = null;
                RenderStatus();
            }
        }
        catch (Exception error) when (IsDeviceLookupError(error))
        {
            if (!_windowClosed && _phase == Phase.Draft && DeviceExpander.IsExpanded)
            {
                _error = DeviceListError;
                RenderStatus();
            }
        }
        finally
        {
            _loadingDeviceChoices = false;
        }
    }

    private async Task RefreshDefaultDevicesAsync()
    {
        var lookup = ++_defaultDeviceLookup;
        try
        {
            var names = await Task.Run(AudioRecorder.DefaultDeviceNames);
            if (_windowClosed || lookup != _defaultDeviceLookup)
                return;

            _defaultPlaybackName = names.Playback;
            _defaultMicrophoneName = names.Microphone;
            RefreshDeviceSummary();
        }
        catch (Exception error) when (IsDeviceLookupError(error)) { }
    }

    private void OnDeviceSelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshDeviceSummary();

    private void RefreshDeviceSummary()
    {
        var playback = SelectedDevice(PlaybackDevice);
        var microphone = SelectedDevice(MicrophoneDevice);
        var recorder = _phase == Phase.Recording ? _recorder : null;
        PlaybackDeviceName.Text = recorder?.PlaybackDevice.Label
            ?? (playback is { Id: not null } ? playback.Label : _defaultPlaybackName);
        MicrophoneDeviceName.Text = recorder?.MicrophoneDevice.Label
            ?? (microphone is { Id: not null } ? microphone.Label : _defaultMicrophoneName);
    }

    private void RememberAcquiredDefaults(AudioRecorder recorder)
    {
        _defaultDeviceLookup++;
        if (recorder.PlaybackDevice.Id is null)
        {
            _defaultPlaybackName = recorder.PlaybackDevice.Label;
            PlaybackDevice.SelectedIndex = 0;
        }
        if (recorder.MicrophoneDevice.Id is null)
        {
            _defaultMicrophoneName = recorder.MicrophoneDevice.Label;
            MicrophoneDevice.SelectedIndex = 0;
        }
    }

    private static AudioDeviceOption? SelectedDevice(ComboBox picker) => picker.SelectedItem as AudioDeviceOption;

    private static void FillDeviceChoices(ComboBox picker, AudioDeviceOption[] options)
    {
        var id = SelectedDevice(picker)?.Id;
        picker.ItemsSource = options;
        picker.SelectedItem = options.FirstOrDefault(option => option.Id == id) ?? options[0];
    }

    private static bool IsDeviceLookupError(Exception error) =>
        error is COMException or InvalidOperationException or UnauthorizedAccessException;
}
