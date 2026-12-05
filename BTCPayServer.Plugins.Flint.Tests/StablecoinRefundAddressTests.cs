using System;
using BTCPayServer.Plugins.Flint.Services;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// The payer's return address for a cross-chain stablecoin payment: required on Tron and BNB Chain, optional
/// elsewhere, checked for shape against the chain, and never the token contract or the deposit address.
/// </summary>
/// <remarks>
/// A wrong return address is a refund sent to nobody, so the EVM check is the EIP-55 checksum guard rather than a
/// bare regex. The shape check is deliberately shallow beyond that: the conversion service verifies the address for
/// real, and refusing well-formed addresses it would accept would turn away payments.
/// </remarks>
public class StablecoinRefundAddressTests
{
    [Theory]
    [InlineData("ethereum", "0x742d35Cc6634C0532925a3b844Bc454e4438f44e")]
    [InlineData("base", "0x742d35cc6634c0532925a3b844bc454e4438f44e")]
    [InlineData("bsc", "0x742d35Cc6634C0532925a3b844Bc454e4438f44e")]
    [InlineData("tron", "T999999999999999999999999999999999")]
    [InlineData("solana", "So11111111111111111111111111111111111111112")]
    [InlineData("solana", "11111111111111111111111111111111")]                // System Program: 32 base58 chars, decodes to 32 bytes
    [InlineData("solana", "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v")]     // USDC mint: 44 base58 chars, decodes to 32 bytes
    public void A_valid_address_for_the_chain_is_accepted(string chain, string address)
    {
        Assert.True(
            StablecoinRefundAddress.TryNormalize(chain, address, null, null, out var normalized, out var error),
            error);
        Assert.False(string.IsNullOrEmpty(normalized));
    }

    [Theory]
    [InlineData("tron")]
    [InlineData("bsc")]
    public void A_required_chain_refuses_an_empty_address(string chain)
    {
        Assert.True(StablecoinRefundAddress.IsRequiredFor(chain));
        Assert.False(StablecoinRefundAddress.TryNormalize(chain, "  ", null, null, out var normalized, out var error));
        Assert.Null(normalized);
        Assert.Contains("return", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("ethereum")]
    [InlineData("solana")]
    public void An_optional_chain_accepts_an_empty_address(string chain)
    {
        Assert.False(StablecoinRefundAddress.IsRequiredFor(chain));
        Assert.True(StablecoinRefundAddress.TryNormalize(chain, "", null, null, out var normalized, out _));
        Assert.Null(normalized);
    }

    [Theory]
    [InlineData("ethereum", "0x123")]                                        // too short for an EVM address
    [InlineData("tron", "0x742d35Cc6634C0532925a3b844Bc454e4438f44e")]       // an EVM address on Tron
    [InlineData("solana", "0OIl")]                                           // not base58, and too short
    [InlineData("solana", "111111111111111111111111111111111")]             // valid base58 but decodes to 33 bytes, not 32
    [InlineData("bsc", "notanaddress")]
    public void A_malformed_address_is_refused_with_a_reason(string chain, string address)
    {
        Assert.False(StablecoinRefundAddress.TryNormalize(chain, address, null, null, out var normalized, out var error));
        Assert.Null(normalized);
        // One clean per-network message for the payer, with no technical details.
        Assert.StartsWith("This is not a valid ", error);
        Assert.EndsWith(" address.", error);
    }

    [Fact]
    public void The_token_contract_is_refused_as_a_return_address()
    {
        // USDT on Ethereum, correctly EIP-55 checksummed, as the route would carry it.
        const string contract = "0xdAC17F958D2ee523a2206206994597C13D831ec7";
        Assert.False(
            StablecoinRefundAddress.TryNormalize("ethereum", contract, contract, null, out var normalized, out var error));
        Assert.Null(normalized);
        Assert.Contains("not a valid", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_deposit_address_is_refused_as_a_return_address()
    {
        const string deposit = "0x742d35Cc6634C0532925a3b844Bc454e4438f44e";
        Assert.False(
            StablecoinRefundAddress.TryNormalize("ethereum", deposit, null, deposit, out var normalized, out var error));
        Assert.Null(normalized);
        Assert.Contains("not a valid", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_masked_address_keeps_only_its_ends()
    {
        var masked = StablecoinRefundAddress.Mask("0x742d35Cc6634C0532925a3b844Bc454e4438f44e");
        Assert.StartsWith("0x742d", masked);
        Assert.EndsWith("f44e", masked);
        Assert.DoesNotContain("35Cc6634", masked);
    }
}
