using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SteamLib.Abstractions;
using SteamLib.Api.Services;
using SteamLib.Authentication;
using SteamLib.ProtoCore.Enums;
using SteamLibForked.Abstractions.Auth;

namespace SteamLib.SteamMobile;

public class SteamGuardCodeGenerator : ISteamGuardProvider
{
    private static readonly byte[] SteamGuardCodeTranslations =
        "23456789BCDFGHJKMNPQRTVWXY"u8.ToArray();

    private string SharedSecret { get; }

    public SteamGuardCodeGenerator(string sharedSecret)
    {
        SharedSecret = sharedSecret;
    }


    public async ValueTask<string> GetSteamGuardCode()
    {
        var time = await TimeAligner.GetSteamTimeAsync().ConfigureAwait(false);
        return GenerateCode(SharedSecret, time);
    }

    public string GenerateCode()
    {
        return GenerateCode(SharedSecret);
    }


    public static string GenerateCode(string sharedSecret)
    {
        return GenerateCode(sharedSecret, TimeAligner.GetSteamTimeImmediate());
    }

    public static string GenerateCode(string sharedSecret, long time)
    {
        var sharedSecretUnescaped = Regex.Unescape(sharedSecret);
        var sharedSecretArray = Convert.FromBase64String(sharedSecretUnescaped);
        return GenerateCode(sharedSecretArray, time);
    }

    public static string GenerateCode(byte[] sharedSecret, long time)
    {
        var timeArray = new byte[8];

        time /= 30L;

        for (var i = 8; i > 0; i--)
        {
            timeArray[i - 1] = (byte) time;
            time >>= 8;
        }

        using HMACSHA1 hmacGenerator = new();
        hmacGenerator.Key = sharedSecret;
        var hashedData = hmacGenerator.ComputeHash(timeArray);
        var codeArray = new byte[5];

        var b = (byte) (hashedData[19] & 0xF);
        var codePoint = ((hashedData[b] & 0x7F) << 24) | ((hashedData[b + 1] & 0xFF) << 16) |
                        ((hashedData[b + 2] & 0xFF) << 8) | (hashedData[b + 3] & 0xFF);

        for (var i = 0; i < 5; ++i)
        {
            codeArray[i] = SteamGuardCodeTranslations[codePoint % SteamGuardCodeTranslations.Length];
            codePoint /= SteamGuardCodeTranslations.Length;
        }

        return Encoding.UTF8.GetString(codeArray);
    }


    public bool IsSupportedGuardType(ILoginConsumer consumer, EAuthSessionGuardType type)
    {
        return type == EAuthSessionGuardType.DeviceCode;
    }

    public async Task UpdateAuthSession(HttpClient authClient, ILoginConsumer loginConsumer, UpdateAuthSessionModel model,
        CancellationToken cancellationToken = default)
    {
        var time = await TimeAligner.GetSteamTimeAsync(cancellationToken).ConfigureAwait(false);
        var code = GenerateCode(SharedSecret, time);
        var req = AuthRequestHelper.CreateMobileCodeRequest(code, model.ClientId, model.SteamId);
        await AuthenticationServiceApi.UpdateAuthSessionWithSteamGuardCode(authClient, req, cancellationToken)
            .ConfigureAwait(false);
    }
}