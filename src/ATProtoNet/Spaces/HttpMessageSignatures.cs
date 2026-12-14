using System.Text;

namespace ATProtoNet.Spaces;

// The parts of RFC 9421 a space credential's signature and a commit or record MAC have in common: finding
// the one signature an application means, and building the base it covers.
internal static class HttpMessageSignatures
{
    // Finds the one signature tagged tag, and checks that it covers exactly components (in their serialized
    // form) and that its alg and keyid, where it names them, are the expected ones.
    //
    // The tag identifies it because labels carry no meaning: an intermediary may change them. Other
    // parameters are covered by the signature but not interpreted.
    //
    // Returns: The signature's parameters in canonical form, as its base carries them, and its bytes.
    //
    // Throws FormatException: There is no such signature, or more than one, or it does not qualify.
    public static (string Parameters, byte[] Signature) Find(
        string? signatureInput, string? signature, string tag, string components, string algorithm, string keyId)
    {
        var inputs = StructuredFields.ParseDictionary(signatureInput ?? string.Empty);
        var signatures = StructuredFields.ParseDictionary(signature ?? string.Empty);

        var (label, input) = FindTagged(inputs, tag)
            ?? throw new FormatException($"There is no signature tagged \"{tag}\".");

        if (signatures.Duplicated(label) ||
            signatures.Get(label) is not StructuredFields.Item { Value: byte[] bytes, Parameters.Count: 0 })
        {
            throw new FormatException($"The signature tagged \"{tag}\" is missing, repeated or not a bare byte sequence.");
        }

        RequireComponents(input, components);
        RequireParameter(input, "alg", algorithm);
        RequireParameter(input, "keyid", keyId);
        return (StructuredFields.Serialize(input), bytes);
    }

    // The one member of a Signature-Input or Accept-Signature field tagged tag, or null when there is none.
    //
    // Throws FormatException: There is more than one, or its label is repeated. RFC 8941 would resolve a
    // repeated label by taking the last, but across field lines that is ambiguous.
    public static (string Label, StructuredFields.InnerList Input)? FindTagged(StructuredFields.Dictionary inputs, string tag)
    {
        var tagged = inputs.Members
            .Where(member => member.Value is StructuredFields.InnerList list && Parameter(list, "tag") as string == tag)
            .ToList();

        return tagged.Count switch
        {
            0 => null,
            1 when !inputs.Duplicated(tagged[0].Key) => (tagged[0].Key, (StructuredFields.InnerList)tagged[0].Value),
            _ => throw new FormatException($"There is more than one signature tagged \"{tag}\"."),
        };
    }

    // Throws FormatException: The signature covers anything but exactly components, in order.
    public static void RequireComponents(StructuredFields.InnerList input, string components)
    {
        if (StructuredFields.Serialize(input with { Parameters = [] }) != components)
            throw new FormatException($"The signature must cover exactly {components}, in order.");
    }

    // Throws FormatException: The signature carries the parameter with another value.
    public static void RequireParameter(StructuredFields.InnerList input, string name, string expected)
    {
        if (Parameter(input, name) is { } value && value as string != expected)
            throw new FormatException($"The signature's {name} must be \"{expected}\".");
    }

    public static object? Parameter(StructuredFields.InnerList input, string name) =>
        input.Parameters.FirstOrDefault(parameter => parameter.Key == name).Value;

    // The signature base (RFC 9421 section 2.5): a line per component, whose names come in their serialized
    // form, then the signature's parameters.
    public static byte[] Base(string parameters, params ReadOnlySpan<(string Component, string Value)> components)
    {
        var sb = new StringBuilder();
        foreach (var (component, value) in components)
            sb.Append(component).Append(": ").Append(value.Trim()).Append('\n');

        return Encoding.UTF8.GetBytes(sb.Append("\"@signature-params\": ").Append(parameters).ToString());
    }
}
