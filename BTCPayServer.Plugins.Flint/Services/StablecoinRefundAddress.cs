using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NBitcoin.DataEncoders;

namespace BTCPayServer.Plugins.Flint.Services;

/// <summary>
/// A payer's return address for a cross-chain stablecoin payment: where the conversion service sends the money
/// back when a conversion cannot be completed or lands too late to settle the invoice.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it is collected before the deposit address is shown.</b> The cross-chain receive hands the conversion
/// service a return address with the quote (<c>ReceivePaymentMethod.CrossChain.refundAddress</c>); once the deposit
/// address exists the payer has somewhere to send to, and a conversion that then fails has nowhere to go unless the
/// address was given up front. A payment sent from an exchange is the case that needs it most: the exchange's
/// sending address cannot receive a refund, so without a return address the money is stuck (the #8508 and #8583
/// incidents).
/// </para>
/// <para>
/// <b>Required on the chains where a stuck payment cannot be unwound.</b> On Tron and BNB Chain a return address is
/// mandatory; on the others it is offered but optional. The shape is checked here against the chain - the EVM check
/// is the EIP-55 checksum guard the send path already uses, so a transposed digit in a return address is caught -
/// and the conversion service verifies the address for real. This only rejects what is plainly not an address on
/// that network, the token contract, or the deposit address itself.
/// </para>
/// </remarks>
public static class StablecoinRefundAddress
{
    /// <summary>
    /// Chains that must carry a return address, as the provider spells them (<see cref="StablecoinPayments"/>). An
    /// exchange withdrawal on these cannot be refunded to its source, so the conversion service needs somewhere to
    /// return a failed or late conversion to.
    /// </summary>
    public static readonly IReadOnlyList<string> RequiredChains = new[] { "bsc", "tron" };

    private static readonly Regex TronAddress = new("^T[1-9A-HJ-NP-Za-km-z]{33}$", RegexOptions.CultureInvariant);

    /// <summary>One clear message for the payer, naming the network and nothing technical.</summary>
    private static string NotValid(string? chain) =>
        $"This is not a valid {StablecoinPayments.ChainName(chain ?? string.Empty)} address.";

    /// <summary>
    /// A Solana address is the base58 encoding of a 32-byte public key - validated by decoding to exactly 32 bytes,
    /// not by a character-count range (a valid address is 32 to 44 characters, so a length rule both over- and
    /// under-admits).
    /// </summary>
    private static bool IsSolanaAddress(string value)
    {
        try
        {
            return Encoders.Base58.DecodeData(value).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Whether a return address is mandatory on <paramref name="chain"/>.</summary>
    public static bool IsRequiredFor(string? chain) =>
        chain is not null && RequiredChains.Any(c => StablecoinPayments.Same(c, chain));

    /// <summary>
    /// Checks a payer-supplied return address for the chosen route. An empty address is accepted unless the chain
    /// requires one. A non-empty address must be a well-formed address on the chain, and neither the token contract
    /// nor the deposit address. On success <paramref name="normalized"/> is the address to store (EIP-55 checksummed
    /// on EVM, trimmed otherwise, or <c>null</c> when left blank on a chain that allows it); on failure
    /// <paramref name="error"/> is a sentence for the payer.
    /// </summary>
    public static bool TryNormalize(
        string? chain,
        string? address,
        string? contractAddress,
        string? depositAddress,
        out string? normalized,
        out string? error)
    {
        normalized = null;
        error = null;
        var trimmed = address?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            if (IsRequiredFor(chain))
            {
                error = "Enter the address to return the payment to if the conversion cannot be completed.";
                return false;
            }
            return true;
        }

        string candidate;
        if (StablecoinPayments.Same(chain, "solana"))
        {
            if (!IsSolanaAddress(trimmed)) { error = NotValid(chain); return false; }
            candidate = trimmed;
        }
        else if (StablecoinPayments.Same(chain, "tron"))
        {
            if (!TronAddress.IsMatch(trimmed)) { error = NotValid(chain); return false; }
            candidate = trimmed;
        }
        else
        {
            // Every other offered chain is EVM. Reuse the EIP-55 checksum guard the send path uses, so a return
            // address with a transposed digit is refused rather than quietly sending a failed refund to nobody.
            if (!SweepDestinationResolver.TryParseEvm(trimmed, out var evm, out _))
            {
                error = NotValid(chain);
                return false;
            }
            candidate = evm!;
        }

        // The token contract and the deposit address are both well-formed addresses on the chain, so they pass the
        // shape check above; rejected here, they still get the same one clear message rather than leaking what we
        // matched them against.
        if (!string.IsNullOrEmpty(contractAddress) && string.Equals(candidate, contractAddress, StringComparison.OrdinalIgnoreCase))
        {
            error = NotValid(chain);
            return false;
        }
        if (!string.IsNullOrEmpty(depositAddress) && string.Equals(candidate, depositAddress, StringComparison.OrdinalIgnoreCase))
        {
            error = NotValid(chain);
            return false;
        }

        normalized = candidate;
        return true;
    }

    /// <summary>A return address trimmed to its ends for notes and the history page: the full value is never shown.</summary>
    public static string Mask(string? address)
    {
        if (string.IsNullOrEmpty(address))
            return string.Empty;
        return address.Length <= 12 ? address : $"{address[..6]}...{address[^4..]}";
    }
}
