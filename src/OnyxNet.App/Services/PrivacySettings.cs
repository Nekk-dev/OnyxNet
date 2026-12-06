using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;

namespace OnyxNet.App.Services;

public sealed class PrivacySettings : IPrivacySettings
{
    private readonly ISettingsStore _settings;
    private volatile bool _mask;

    public PrivacySettings(ISettingsStore settings)
    {
        _settings = settings;
        _ = LoadAsync();
    }

    public bool MaskAddresses => _mask;
    public event EventHandler? Changed;

    public string Address(string address) => _mask ? AddressMask.Mask(address) : address;

    private async Task LoadAsync()
    {
        try
        {
            var v = await _settings.GetAsync(SettingKeys.MaskAddresses).ConfigureAwait(false);
            if (bool.TryParse(v, out var b) && b != _mask) { _mask = b; Changed?.Invoke(this, EventArgs.Empty); }
        }
        catch (Exception) { /* default: not masked */ }
    }

    public async Task SetMaskAddressesAsync(bool value)
    {
        _mask = value;
        Changed?.Invoke(this, EventArgs.Empty);
        await _settings.SetAsync(SettingKeys.MaskAddresses, value.ToString()).ConfigureAwait(false);
    }
}
