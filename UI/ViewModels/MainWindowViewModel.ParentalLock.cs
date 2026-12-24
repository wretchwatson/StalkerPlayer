using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StalkerPlayer.Core;
using StalkerPlayer.Storage;

namespace StalkerPlayer.UI.ViewModels;

/// <summary>
/// Ebeveyn kilidi (IPTVnator parental-lock sözleşmesinin Windows karşılığı):
/// PIN 4–8 rakam, PBKDF2 özeti; kilit birimi kategori. Kilit aktifken kilitli
/// kategoriler ve öğeleri listelerde hiç görünmez; tek iz, kategori listesinin
/// altındaki "N kategori kilitli" satırıdır. Açılım yalnızca bellekdedir —
/// her açılışta ve 15 dk hareketsizlikte yeniden kilitlenir. PIN penceresini
/// View sağlar (PinPromptRequested); VM PIN'i pencereden ister.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>Kilitli kategori yer tutucusunun sahte id'si.</summary>
    public const string LockedCategoryId = "__locked__";

    private static readonly TimeSpan ParentalIdleRelock = TimeSpan.FromMinutes(15);

    private HashSet<(StalkerContentType Type, string CategoryId)> _lockedCategories = [];
    private bool _unlockedSession = true;
    private DateTime _lastActivityUtc = DateTime.UtcNow;
    private int _pinFailures;
    private DateTime _pinLockUntilUtc = DateTime.MinValue;
    private readonly object _idleLock = new();
    private CancellationTokenSource? _idleCts;
    private Task? _idleTask;

    /// <summary>View tarafından atanır: (başlık, açıklama) → girilen PIN veya null (iptal).</summary>
    public Func<string, string, string?>? PinPromptRequested { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsParentalLockActive))]
    private bool _parentalLockEnabled;

    /// <summary>Kilit etkin mi (özellik açık VE oturum kilitli)?</summary>
    public bool IsParentalLockActive => ParentalLockEnabled && !_unlockedSession;

    [ObservableProperty]
    private string _lockStateText = "Ebeveyn kilidi kapalı.";

    [ObservableProperty]
    private string _categoryLockButtonText = "🔒 Seçili kategoriyi kilitle";

    private string? PromptPin(string title, string prompt) =>
        PinPromptRequested?.Invoke(title, prompt);

    partial void OnStatusChanged(string value) => TouchActivity();

    private void TouchActivity() => _lastActivityUtc = DateTime.UtcNow;

    /// <summary>Bağlantı sonrası / başlangıçta kilit durumunu depodan tazeler.</summary>
    private void RefreshParentalState()
    {
        ParentalLockEnabled = _store.IsParentalLockEnabled;
        if (ParentalLockEnabled && _store.GetPinHash() is null)
            ParentalLockEnabled = false; // özet yoksa özellik anlamsız; kapalı say
        _unlockedSession = !ParentalLockEnabled;
        ReloadLockedCategories();
        UpdateLockTexts();
        if (!IsParentalLockActive)
            EnsureIdleTimer();
    }

    private void ReloadLockedCategories()
    {
        _lockedCategories = _portalKey is null
            ? []
            : [.. _store.GetLockedCategories(_portalKey)];
    }

    /// <summary>Kategori şu an gizli mi? (kilit etkin VE kayıtlı kilitli)</summary>
    public bool IsCategoryLockedActive(StalkerContentType type, string categoryId) =>
        IsParentalLockActive && categoryId.Length > 0 &&
        _lockedCategories.Contains((type, categoryId));

    public int LockedCategoryCount(StalkerContentType type) =>
        IsParentalLockActive ? _lockedCategories.Count(c => c.Type == type) : 0;

    private void UpdateLockTexts()
    {
        OnPropertyChanged(nameof(IsParentalLockActive));
        LockStateText = !ParentalLockEnabled
            ? "Ebeveyn kilidi kapalı."
            : IsParentalLockActive
                ? "Kilit aktif — kilitli kategoriler gizli. Açmak için kilitli satırına tıkla."
                : "Kilit açık — 15 dk hareketsiz kalınca kilitlenir.";
        UpdateCategoryLockText();
    }

    private void UpdateCategoryLockText()
    {
        var selected = SelectedCategory;
        var isLocked = selected is not null && _portalKey is not null &&
                       _lockedCategories.Contains((CurrentType, selected.Id));
        CategoryLockButtonText = isLocked ? "🔓 Seçili kategorinin kilidini aç" : "🔒 Seçili kategoriyi kilitle";
    }

    private bool VerifyPinAttempt(string pin)
    {
        if (DateTime.UtcNow < _pinLockUntilUtc)
        {
            Status = "Çok fazla yanlış PIN — 30 sn bekle.";
            return false;
        }
        if (_store.VerifyPin(pin))
        {
            _pinFailures = 0;
            return true;
        }

        _pinFailures++;
        if (_pinFailures >= 5)
        {
            _pinFailures = 0;
            _pinLockUntilUtc = DateTime.UtcNow.AddSeconds(30);
            Status = "5 yanlış PIN — 30 sn kilitlendi.";
        }
        return false;
    }

    private bool UnlockWithPin(string pin)
    {
        if (!VerifyPinAttempt(pin))
            return false;
        _unlockedSession = true;
        TouchActivity();
        EnsureIdleTimer();
        UpdateLockTexts();
        return true;
    }

    [RelayCommand]
    private void LockNow()
    {
        if (!ParentalLockEnabled)
            return;
        _unlockedSession = false;
        UpdateLockTexts();
        ReloadSectionIfConnected();
        Status = "Ebeveyn kilidi etkinleştirildi.";
    }

    private void ReloadSectionIfConnected()
    {
        if (_session is not null)
            _ = SwitchSectionAsync(ActiveSection);
    }

    private void EnsureIdleTimer()
    {
        lock (_idleLock)
        {
            if (_idleTask is { IsCompleted: false })
                return;
            _idleCts?.Dispose();
            _idleCts = new CancellationTokenSource();
            var token = _idleCts.Token;
            _idleTask = Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(15), token);
                        if (ParentalLockEnabled && !IsParentalLockActive &&
                            DateTime.UtcNow - _lastActivityUtc > ParentalIdleRelock)
                        {
                            var dispatcher = System.Windows.Application.Current?.Dispatcher;
                            if (dispatcher is not null)
                                await dispatcher.InvokeAsync(LockNow);
                            return;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // VM kapanıyor.
                }
            });
        }
    }

    // ---- Komutlar ---------------------------------------------------------------

    /// <summary>Etkinleştirme (yeni PIN) veya PIN değiştirme (önce mevcut PIN doğrulanır).</summary>
    [RelayCommand]
    private void SetupParentalLock()
    {
        if (ParentalLockEnabled)
        {
            var current = PromptPin("Mevcut PIN", "PIN değiştirme için mevcut PIN'i gir:");
            if (current is null)
                return;
            if (!VerifyPinAttempt(current))
            {
                Status = "Mevcut PIN yanlış.";
                return;
            }
        }

        var pin1 = PromptPin("Yeni PIN", "Yeni PIN (4–8 rakam):");
        if (pin1 is null)
            return;
        if (!ParentalPin.IsValidPin(pin1))
        {
            Status = "PIN 4–8 rakam olmalı.";
            return;
        }
        var pin2 = PromptPin("Yeni PIN tekrar", "Yeni PIN'i tekrar gir:");
        if (pin2 is null)
            return;
        if (pin1 != pin2)
        {
            Status = "PIN'ler eşleşmiyor.";
            return;
        }

        _store.SetPinHash(ParentalPin.Hash(pin1));
        _store.SetParentalLockEnabled(true);
        ParentalLockEnabled = true;
        _unlockedSession = true; // az önce ayarlayan oturum açık kalır (IPTVnator)
        TouchActivity();
        EnsureIdleTimer();
        UpdateLockTexts();
        ReloadSectionIfConnected();
        Status = "Ebeveyn kilidi açıldı.";
    }

    /// <summary>Kapatma mevcut PIN'i her durumda doğrular; kilitler korunur (sonraki açılışta geçerli).</summary>
    [RelayCommand]
    private void DisableParentalLock()
    {
        if (!ParentalLockEnabled)
            return;

        var current = PromptPin("Mevcut PIN", "Kilidi kapatmak için mevcut PIN'i gir:");
        if (current is null)
            return;
        if (!VerifyPinAttempt(current))
        {
            Status = "PIN yanlış — kilit kapatılmadı.";
            return;
        }

        _store.SetParentalLockEnabled(false);
        ParentalLockEnabled = false;
        _unlockedSession = true;
        UpdateLockTexts();
        ReloadSectionIfConnected();
        Status = "Ebeveyn kilidi kapatıldı (kilitlenmiş kategoriler korundu).";
    }

    /// <summary>Seçili kategoriyi kilitler/açar (yalnızca kilit açıkken).</summary>
    [RelayCommand]
    private void ToggleSelectedCategoryLock()
    {
        if (_portalKey is null || SelectedCategory is null ||
            SelectedCategory.Id.Length == 0 || SelectedCategory.Id == LockedCategoryId)
            return;
        if (!ParentalLockEnabled || IsParentalLockActive)
        {
            Status = "Kategori kilidi için önce PIN ile aç.";
            return;
        }

        var type = CurrentType;
        var key = (type, SelectedCategory.Id);
        var nowLocked = !_lockedCategories.Contains(key);
        _store.SetCategoryLocked(_portalKey, type, SelectedCategory.Id, nowLocked);
        if (nowLocked)
            _lockedCategories.Add(key);
        else
            _lockedCategories.Remove(key);

        UpdateCategoryLockText();
        ReloadSectionIfConnected();
        Status = nowLocked
            ? $"'{SelectedCategory.Title}' kilitlendi."
            : $"'{SelectedCategory.Title}' kilidi açıldı.";
    }

    /// <summary>
    /// Kilitli yer tutucu kategorisi seçildi: PIN sorulur; doğruysa kilit açılır ve
    /// bölüm yeniden yüklenir, değilse seçim "Tümü"ne geri döner.
    /// </summary>
    private void HandleLockedCategorySelected()
    {
        var pin = PromptPin("Ebeveyn kilidi", "Kilitli kategorileri açmak için PIN gir:");
        if (pin is not null && UnlockWithPin(pin))
        {
            Status = "Kilit açıldı.";
            ReloadSectionIfConnected();
            return;
        }

        var fallback = Categories.FirstOrDefault(c => c.Id != LockedCategoryId);
        if (fallback is not null && SelectedCategory?.Id == LockedCategoryId)
            SelectedCategory = fallback;
    }
}
