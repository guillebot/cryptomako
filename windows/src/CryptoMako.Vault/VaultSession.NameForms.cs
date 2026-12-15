using System.Text;

namespace CryptoMako.Vault;

public sealed partial class VaultSession
{
    /// <summary>
    /// Older Windows builds wrote encrypted names as base64url without '=' padding. The padded and
    /// unpadded forms decrypt to the same cleartext name, so they are one entry. When both exist,
    /// keep the padded (Cryptomator-standard) one. Nothing is renamed or deleted.
    /// </summary>
    private List<VaultNode> DedupePaddingForms(List<VaultNode> nodes)
    {
        var byName = new Dictionary<string, VaultNode>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var n in nodes)
        {
            if (!byName.TryGetValue(n.CleartextName, out var kept))
            {
                byName[n.CleartextName] = n;
                order.Add(n.CleartextName);
                continue;
            }
            if (IsUnpaddedForm(kept) && !IsUnpaddedForm(n))
                byName[n.CleartextName] = n;
        }
        return order.Select(k => byName[k]).ToList();
    }

    /// <summary>True when the node's ciphertext name (or its .c9s long name) lacks '=' padding.</summary>
    private bool IsUnpaddedForm(VaultNode n)
    {
        var padded = WithCryptor(c => c.EncryptFileName(n.CleartextName, Encoding.UTF8.GetBytes(n.ParentDirId))) + ".c9r";
        if (n.CipherName.EndsWith(".c9s", StringComparison.Ordinal))
            return n.CipherName != DirLayout.ShortenedName(padded);
        return n.CipherName != padded;
    }

    /// <summary>
    /// When overwriting, reuse the key of the existing entry with this cleartext name (padded or
    /// older unpadded form), so no duplicate object is created and nothing is deleted.
    /// Returns null when no entry exists.
    /// </summary>
    private async Task<VaultNode?> FindExistingAsync(string parentDirId, string cleartextName, CancellationToken ct)
    {
        var nodes = await ListDirAsync(parentDirId, ct).ConfigureAwait(false);
        return nodes.FirstOrDefault(n => n.CleartextName == cleartextName);
    }

}