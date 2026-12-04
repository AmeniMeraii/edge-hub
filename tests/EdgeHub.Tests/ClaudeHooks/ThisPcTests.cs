using System.Net;
using EdgeHub.ClaudeHooks;
using Microsoft.AspNetCore.Http;

namespace EdgeHub.Tests.ClaudeHooks;

public sealed class ThisPcTests
{
    private static readonly IPAddress Lan = IPAddress.Parse("192.168.1.20");
    private static readonly IPAddress[] Own = [Lan, IPAddress.Parse("fe80::1%12")];

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.2")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("192.168.1.20")]
    [InlineData("::ffff:192.168.1.20")]
    [InlineData("fe80::1%12")]
    public void A_request_from_one_of_the_pcs_addresses_comes_from_the_pc(string remote)
    {
        Assert.True(ThisPc.IsTheCaller(IPAddress.Parse(remote), local: null, Own));
    }

    [Theory]
    [InlineData("192.168.1.42")]
    [InlineData("::ffff:192.168.1.42")]
    [InlineData("fe80::2%12")]
    public void A_request_from_another_device_does_not(string remote)
    {
        Assert.False(ThisPc.IsTheCaller(IPAddress.Parse(remote), local: Lan, Own));
    }

    [Fact]
    public void A_request_to_the_address_it_comes_from_comes_from_the_pc()
    {
        IPAddress address = IPAddress.Parse("10.0.0.5");

        Assert.True(ThisPc.IsTheCaller(address, local: IPAddress.Parse("::ffff:10.0.0.5"), own: []));
    }

    [Fact]
    public void A_request_without_an_address_was_made_inside_the_service()
    {
        Assert.True(ThisPc.IsTheCaller(remote: null, local: null, own: []));
    }

    [Theory]
    [InlineData("172.28.144.7", true)]
    [InlineData("172.28.159.254", true)]
    [InlineData("172.28.160.1", false)]
    [InlineData("::ffff:172.28.150.3", true)]
    [InlineData("fd00:1::42", true)]
    [InlineData("fd00:2::42", false)]
    public void A_wsl_distribution_or_a_virtual_machine_of_the_pc_is_the_pc(string remote, bool isThePc)
    {
        // The host's side of WSL 2 (vEthernet) is 172.28.144.1/20; a guest gets another address of that network.
        VirtualNetwork[] virtualNetworks = [new(IPAddress.Parse("172.28.144.1"), 20), new(IPAddress.Parse("fd00:1::1"), 64)];

        Assert.Equal(isThePc, ThisPc.IsTheCaller(IPAddress.Parse(remote), local: Lan, Own, virtualNetworks));
    }

    [Theory]
    [InlineData("192.0.2.50", true)]
    [InlineData("::ffff:192.0.2.50", true)]
    [InlineData("192.0.2.51", false)]
    [InlineData("127.0.0.1", false)]
    public void Only_the_tablets_addresses_may_decide_when_they_are_set(string remote, bool mayDecide)
    {
        var connection = new DefaultHttpContext().Connection;
        connection.RemoteIpAddress = IPAddress.Parse(remote);

        Assert.Equal(mayDecide, ThisPc.MayDecide(connection, [IPAddress.Parse("192.0.2.50")]));
    }

    [Fact]
    public void Any_other_device_may_decide_without_tablet_addresses()
    {
        var connection = new DefaultHttpContext().Connection;
        connection.RemoteIpAddress = IPAddress.Parse("192.0.2.51");

        Assert.True(ThisPc.MayDecide(connection, []));
    }

    [Fact]
    public void A_request_is_taken_as_the_pcs_when_its_addresses_cannot_be_read()
    {
        Assert.True(ThisPc.IsTheCaller(IPAddress.Parse("192.168.1.42"), local: Lan, own: null));
    }

    [Fact]
    public void A_hook_is_only_taken_from_the_pc_itself_when_its_addresses_cannot_be_read()
    {
        // Refusing Allow is the safe side of not knowing; accepting a hook is not.
        Assert.False(ThisPc.IsSurelyTheCaller(IPAddress.Parse("192.168.1.42"), local: Lan, own: null));
        Assert.True(ThisPc.IsSurelyTheCaller(IPAddress.Parse("127.0.0.1"), local: Lan, own: null));
        Assert.True(ThisPc.IsSurelyTheCaller(Lan, local: Lan, own: null));
        Assert.True(ThisPc.IsSurelyTheCaller(Lan, local: IPAddress.Parse("127.0.0.1"), own: Own));
    }

    [Fact]
    public void A_link_local_address_of_a_virtual_adapter_does_not_make_every_link_local_device_the_pc()
    {
        // Every adapter has an fe80::/64 address: the PC's own are among its addresses already.
        VirtualNetwork[] virtualNetworks = [new(IPAddress.Parse("fe80::9:8:7:6"), 64), new(IPAddress.Parse("172.28.144.1"), 20)];

        Assert.False(ThisPc.IsTheCaller(IPAddress.Parse("fe80::1234:5678:9abc:def0"), local: Lan, Own, virtualNetworks));
        Assert.True(ThisPc.IsTheCaller(IPAddress.Parse("172.28.144.7"), local: Lan, Own, virtualNetworks));
    }

    [Fact]
    public void Knows_the_pcs_own_addresses()
    {
        IReadOnlyList<IPAddress>? own = ThisPc.OwnAddresses();

        Assert.NotNull(own);
        Assert.Contains(own, IPAddress.IsLoopback);
    }
}
