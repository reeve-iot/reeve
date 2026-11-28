using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;

namespace Reeve.Infrastructure.Tests.Authentication;

internal sealed class VirtualAuthenticator : IDisposable
{
    private readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] credentialId = RandomNumberGenerator.GetBytes(32);

    private byte[]? userHandle;

    private uint signCount;

    public byte[] CredentialId => credentialId;

    public string CreateAttestationResponse(string optionsJson, string rpId, string origin)
    {
        var options = CredentialCreateOptions.FromJson(optionsJson);
        userHandle = options.User.Id;

        var clientDataJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "webauthn.create",
            challenge = Base64Url(options.Challenge),
            origin,
            crossOrigin = false,
        });

        var parameters = key.ExportParameters(includePrivateParameters: false);

        var coseKey = EncodeCoseEc2Key(parameters.Q.X!, parameters.Q.Y!);
        var authData = BuildAuthenticatorData(rpId, credentialId, coseKey);
        var attestationObject = EncodeNoneAttestationObject(authData);

        var response = new AuthenticatorAttestationRawResponse
        {
            Id = Base64Url(credentialId),
            RawId = credentialId,
            Type = PublicKeyCredentialType.PublicKey,
            Response = new AuthenticatorAttestationRawResponse.AttestationResponse
            {
                AttestationObject = attestationObject,
                ClientDataJson = clientDataJson,
            },
        };

        return JsonSerializer.Serialize(response);
    }

    public string CreateAssertionResponse(string optionsJson, string rpId, string origin, bool userVerified)
    {
        var options = AssertionOptions.FromJson(optionsJson);

        var clientDataJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "webauthn.get",
            challenge = Base64Url(options.Challenge),
            origin,
            crossOrigin = false,
        });

        var authData = new List<byte>();
        authData.AddRange(SHA256.HashData(Encoding.UTF8.GetBytes(rpId)));
        authData.Add((byte)(0x01 | (userVerified ? 0x04 : 0x00)));
        authData.AddRange(BitConverter.GetBytes(++signCount).Reverse());
        var authDataBytes = authData.ToArray();

        var signed = authDataBytes.Concat(SHA256.HashData(clientDataJson)).ToArray();
        var signature = key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        var response = new AuthenticatorAssertionRawResponse
        {
            Id = Base64Url(credentialId),
            RawId = credentialId,
            Type = PublicKeyCredentialType.PublicKey,
            Response = new AuthenticatorAssertionRawResponse.AssertionResponse
            {
                AuthenticatorData = authDataBytes,
                ClientDataJson = clientDataJson,
                Signature = signature,
                UserHandle = userHandle,
            },
        };

        return JsonSerializer.Serialize(response);
    }

    public void Dispose() => key.Dispose();

    private static byte[] BuildAuthenticatorData(string rpId, byte[] credentialId, byte[] coseKey)
    {
        var buffer = new List<byte>();
        buffer.AddRange(SHA256.HashData(Encoding.UTF8.GetBytes(rpId)));
        buffer.Add(0x01 | 0x04 | 0x40);
        buffer.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x00 });

        buffer.AddRange(new byte[16]);
        buffer.Add((byte)(credentialId.Length >> 8));
        buffer.Add((byte)(credentialId.Length & 0xFF));
        buffer.AddRange(credentialId);
        buffer.AddRange(coseKey);

        return [.. buffer];
    }

    private static byte[] EncodeCoseEc2Key(byte[] x, byte[] y)
    {
        var buffer = new List<byte> { 0xA5 };

        buffer.Add(0x01); buffer.Add(0x02);
        buffer.Add(0x03); buffer.Add(0x26);
        buffer.Add(0x20); buffer.Add(0x01);
        buffer.Add(0x21); AddByteString(buffer, x);
        buffer.Add(0x22); AddByteString(buffer, y);

        return [.. buffer];
    }

    private static byte[] EncodeNoneAttestationObject(byte[] authData)
    {
        var buffer = new List<byte> { 0xA3 };

        AddTextString(buffer, "fmt");
        AddTextString(buffer, "none");

        AddTextString(buffer, "attStmt");
        buffer.Add(0xA0);

        AddTextString(buffer, "authData");
        AddByteString(buffer, authData);

        return [.. buffer];
    }

    private static void AddTextString(List<byte> buffer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        AddHeader(buffer, majorType: 3, length: bytes.Length);
        buffer.AddRange(bytes);
    }

    private static void AddByteString(List<byte> buffer, byte[] value)
    {
        AddHeader(buffer, majorType: 2, length: value.Length);
        buffer.AddRange(value);
    }

    private static void AddHeader(List<byte> buffer, int majorType, int length)
    {
        var prefix = (byte)(majorType << 5);
        if (length <= 23)
        {
            buffer.Add((byte)(prefix | length));
        }
        else if (length <= byte.MaxValue)
        {
            buffer.Add((byte)(prefix | 24));
            buffer.Add((byte)length);
        }
        else
        {
            buffer.Add((byte)(prefix | 25));
            buffer.Add((byte)(length >> 8));
            buffer.Add((byte)(length & 0xFF));
        }
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
