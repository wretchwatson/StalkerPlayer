namespace StalkerPlayer.Stalker;

/// <summary>Token geçersiz/süresi dolmuş (HTTP 200 + metin gövdeyle gelen paneller dahil).</summary>
public sealed class StalkerAuthException(string message) : Exception(message);

/// <summary>Panelin reddettiği/bozuk yanıtı (bloklu hesap vb.).</summary>
public sealed class StalkerPortalException(string message) : Exception(message);

/// <summary>get_profile status:2 — kullanıcı adı/şifre gerekli ama config'de yok.</summary>
public sealed class StalkerCredentialsRequiredException(string message) : Exception(message);
