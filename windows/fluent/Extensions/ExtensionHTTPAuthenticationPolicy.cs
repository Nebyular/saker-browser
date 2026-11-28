using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record HTTPAuthCredential(string Username,string Password);

// Pure shape/transport bounds only. Calling this is not authorization: the
// coordinator checks the exact owner, grants, endpoint/lease and native task.
internal static class ExtensionHTTPAuthenticationPolicy
{
    internal static void Validate(string? username,string? password)
    {
        if(username==null || password==null || username.Contains('\0') || password.Contains('\0')
            || Encoding.UTF8.GetByteCount(username)>16384 || Encoding.UTF8.GetByteCount(password)>16384)
            throw new ArgumentException("Invalid HTTP authentication credential.");
        // This Curl task uses Credential::isEmpty to mean no credential. Do
        // not accept an all-empty result and pretend those bytes were retried.
        if(username.Length==0 && password.Length==0)throw new NotSupportedException("The native transport cannot represent two empty authentication fields.");
    }
    internal static HTTPAuthCredential ReadCredential(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected authentication strings.");
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in value.EnumerateObject())if(!names.Add(property.Name) || property.Name is not ("username" or "password"))throw new ArgumentException("Invalid authentication properties.");
        if(!value.TryGetProperty("username",out var u) || u.ValueKind!=JsonValueKind.String || !value.TryGetProperty("password",out var p) || p.ValueKind!=JsonValueKind.String)throw new ArgumentException("Expected authentication strings.");
        var user=u.GetString()!;var password=p.GetString()!;Validate(user,password);return new(user,password);
    }
}
