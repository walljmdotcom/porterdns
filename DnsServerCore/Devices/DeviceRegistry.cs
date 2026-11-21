#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Devices;

/// <summary>A DHCP lease as the device registry sees it.</summary>
internal sealed record DeviceLease(
    string Scope,
    IPAddress Address,
    MacAddress Mac,
    string? HostName,
    bool Reserved,
    DateTime ObtainedAt,
    DateTime ExpiresAt
);

/// <summary>Reads every scope's leases as they are now.</summary>
internal delegate IReadOnlyList<DeviceLease> LeaseReader();

/// <summary>Looks up the name a PTR record gives an address, or null when there is none.</summary>
internal delegate Task<string?> ReverseNameResolver(IPAddress address, CancellationToken cancellationToken);

internal enum DeviceNameSource : byte
{
    Console,
    Dhcp,
    ReverseDns,
    None,
}

/// <summary>A device as it stood when it was read. Addresses are most recent first.</summary>
internal sealed record DeviceView(
    string Id,
    string? Name,
    DeviceNameSource NameSource,
    MacAddress? Mac,
    IReadOnlyList<IPAddress> Addresses,
    DateTime FirstSeenAt,
    DateTime LastSeenAt,
    DeviceLease? Lease
);

/// <summary>
/// The devices on the network. A device on Porter's own segment is keyed by its MAC, learned from the host's ARP
/// table and from DHCP leases; a device whose queries arrive through another router has only its IP address. Names
/// come from the console, then the DHCP lease, then reverse DNS. A device is seen when it sends a DNS query, when
/// it takes a lease, and when it first appears in the ARP table; ARP entries alone don't keep it seen, since the
/// kernel can hold a neighbor long after it leaves.
/// </summary>
internal sealed class DeviceRegistry : IAsyncDisposable
{
    public const int MaxNameLength = 100;

    /// <summary>A device with no name given in the console is forgotten after this long unseen.</summary>
    public static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(90);

    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    /// <summary>How long a reverse DNS name is kept before it is looked up again.</summary>
    public static readonly TimeSpan ReverseDnsAge = TimeSpan.FromDays(1);

    private const string FileName = "devices.json";

    // Bounds the work a burst of queries from many addresses can cause between polls.
    private const int MaxPendingQueries = 4096;

    private const int MaxAddresses = 8;
    private const int MaxReverseLookupsPerPoll = 8;

    private readonly string _path;
    private readonly LogManager _log;
    private readonly IArpSource _arp;
    private readonly LeaseReader _leases;
    private readonly ReverseNameResolver _resolveName;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();

    private readonly Dictionary<string, Device> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<MacAddress, Device> _byMac = [];
    private readonly Dictionary<IPAddress, Device> _byAddress = [];

    private ConcurrentDictionary<IPAddress, DateTime> _queried = new();
    private int _pendingQueries;
    private bool _dirty;
    private Task? _loop;

    private DeviceRegistry(
        string configFolder,
        LogManager log,
        IArpSource arp,
        LeaseReader leases,
        ReverseNameResolver resolveName,
        TimeProvider time
    )
    {
        _path = Path.Combine(configFolder, FileName);
        _log = log;
        _arp = arp;
        _leases = leases;
        _resolveName = resolveName;
        _time = time;
    }

    /// <summary>Reads the devices saved in the config folder.</summary>
    public static async Task<DeviceRegistry> OpenAsync(
        string configFolder,
        LogManager log,
        IArpSource arp,
        LeaseReader leases,
        ReverseNameResolver resolveName,
        TimeProvider time,
        CancellationToken cancellationToken
    )
    {
        DeviceRegistry registry = new(configFolder, log, arp, leases, resolveName, time);
        await registry.LoadAsync(cancellationToken);
        return registry;
    }

    /// <summary>Polls now and then every <see cref="PollInterval"/> until disposed.</summary>
    public void Start()
    {
        lock (_lock)
            _loop ??= Task.Run(RunAsync);
    }

    /// <summary>Notes that a DNS query arrived from <paramref name="address"/>. Called for every query.</summary>
    public void ObserveQuery(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return;

        ConcurrentDictionary<IPAddress, DateTime> queried = Volatile.Read(ref _queried);
        DateTime now = _time.GetUtcNow().UtcDateTime;

        if (queried.TryGetValue(address, out _))
        {
            queried[address] = now;
            return;
        }

        if (Volatile.Read(ref _pendingQueries) >= MaxPendingQueries)
            return;

        if (queried.TryAdd(address, now))
            Interlocked.Increment(ref _pendingQueries);
    }

    /// <summary>Devices seen at or after <paramref name="since"/>, most recently seen first.</summary>
    public IReadOnlyList<DeviceView> List(DateTime since)
    {
        IReadOnlyList<DeviceLease> leases = ReadLeases();

        lock (_lock)
        {
            return
            [
                .. _byId.Values
                    .Where(device => device.LastSeenAt >= since)
                    .OrderByDescending(static device => device.LastSeenAt)
                    .ThenBy(static device => device.Id, StringComparer.Ordinal)
                    .Select(device => device.ToView(leases)),
            ];
        }
    }

    public DeviceView? Get(string id)
    {
        IReadOnlyList<DeviceLease> leases = ReadLeases();

        lock (_lock)
            return _byId.TryGetValue(id, out Device? device) ? device.ToView(leases) : null;
    }

    /// <summary>The ID of the device with this MAC, or null when no device has it.</summary>
    public string? IdOf(MacAddress mac)
    {
        lock (_lock)
            return _byMac.TryGetValue(mac, out Device? device) ? device.Id : null;
    }

    /// <summary>Sets the name the console gave a device, or with null goes back to the automatic name.</summary>
    /// <returns>The device, or null when no device has that ID.</returns>
    public async Task<DeviceView?> RenameAsync(string id, string? name, CancellationToken cancellationToken)
    {
        IReadOnlyList<DeviceLease> leases = ReadLeases();
        DeviceView view;

        lock (_lock)
        {
            if (!_byId.TryGetValue(id, out Device? device))
                return null;

            device.ConsoleName = name;
            _dirty = true;
            view = device.ToView(leases);
        }

        await SaveAsync(cancellationToken);
        return view;
    }

    /// <summary>
    /// Merges what the ARP table, the leases, and the queries since the last poll say, looks up names for a few
    /// devices, forgets long-gone ones, and saves.
    /// </summary>
    public async Task PollAsync(CancellationToken cancellationToken)
    {
        await _pollGate.WaitAsync(cancellationToken);
        try
        {
            await PollOnceAsync(cancellationToken);
        }
        finally
        {
            _pollGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();

        Task? loop;
        lock (_lock)
            loop = _loop;

        if (loop is not null)
            await loop;

        try
        {
            await SaveAsync(CancellationToken.None);
        }
        catch (IOException ex)
        {
            _log.Write("The device registry couldn't be saved.", ex);
        }
    }

    private async Task RunAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await PollAsync(_stopping.Token);
                await Task.Delay(PollInterval, _time, _stopping.Token);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Write("The device registry's poll failed.", ex);

                try
                {
                    await Task.Delay(PollInterval, _time, _stopping.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<ArpEntry> arp;
        try
        {
            arp = await _arp.ReadAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write("The device registry couldn't read the ARP table.", ex);
            arp = [];
        }

        IReadOnlyList<DeviceLease> leases = ReadLeases();
        ConcurrentDictionary<IPAddress, DateTime> queried = Interlocked.Exchange(ref _queried, new());
        Interlocked.Exchange(ref _pendingQueries, 0);

        DateTime now = _time.GetUtcNow().UtcDateTime;
        List<(Device Device, IPAddress Address)> lookups;

        lock (_lock)
        {
            foreach (ArpEntry entry in arp)
                Assign(DeviceFor(entry.Mac, now), entry.Address);

            foreach (DeviceLease lease in leases)
            {
                if (lease.ExpiresAt <= now)
                    continue;

                Device device = DeviceFor(lease.Mac, now);
                Assign(device, lease.Address);

                string? hostName = lease.HostName?.Trim().TrimEnd('.');
                if (!string.IsNullOrEmpty(hostName) && (device.DhcpName != hostName))
                {
                    device.DhcpName = hostName;
                    _dirty = true;
                }

                if ((lease.ObtainedAt > device.LastSeenAt) && (lease.ObtainedAt <= now))
                    Seen(device, lease.ObtainedAt);
            }

            foreach (KeyValuePair<IPAddress, DateTime> query in queried)
            {
                if (!_byAddress.TryGetValue(query.Key, out Device? device))
                {
                    if (!CanStandAlone(query.Key))
                        continue;

                    device = Add(null, query.Value);
                    Assign(device, query.Key);
                }

                Seen(device, query.Value);
            }

            Forget(now);
            lookups = ReverseLookupsDue(now);
        }

        foreach ((Device device, IPAddress address) in lookups)
        {
            string? name;
            try
            {
                name = await _resolveName(address, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Write("The device registry's reverse lookup of " + address + " failed.", ex);
                continue;
            }

            name = name?.Trim().TrimEnd('.').ToLowerInvariant();
            if (string.IsNullOrEmpty(name))
                name = null;

            lock (_lock)
            {
                device.ReverseDnsName = name;
                device.ReverseDnsAddress = address;
                device.ReverseDnsCheckedAt = now;
                _dirty = true;
            }
        }

        await SaveAsync(cancellationToken);
    }

    private IReadOnlyList<DeviceLease> ReadLeases()
    {
        try
        {
            return _leases();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            _log.Write("The device registry couldn't read the DHCP leases.", ex);
            return [];
        }
    }

    /// <summary>
    /// Only a private IPv4 address makes a device of its own: an IPv6 query comes from an address the ARP table
    /// can't tie to a MAC, so it would make a second device for a phone already known by MAC.
    /// </summary>
    private static bool CanStandAlone(IPAddress address) =>
        (address.AddressFamily == AddressFamily.InterNetwork) && NetUtilities.IsPrivateIPv4(address)
        && !IPAddress.IsLoopback(address);

    private Device DeviceFor(MacAddress mac, DateTime now) =>
        _byMac.TryGetValue(mac, out Device? device) ? device : Add(mac, now);

    private Device Add(MacAddress? mac, DateTime seenAt)
    {
        Device device = new(NewId(), mac, seenAt, seenAt);
        _byId.Add(device.Id, device);

        if (mac is MacAddress key)
            _byMac.Add(key, device);

        _dirty = true;
        return device;
    }

    private string NewId()
    {
        while (true)
        {
            string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            if (!_byId.ContainsKey(id))
                return id;
        }
    }

    private void Seen(Device device, DateTime at)
    {
        if (at <= device.LastSeenAt)
            return;

        device.LastSeenAt = at;
        _dirty = true;
    }

    /// <summary>
    /// Gives <paramref name="address"/> to <paramref name="device"/>, most recent first, taking it from whichever
    /// device held it. A device known only by that address is the same device, now seen with its MAC, so it is
    /// merged in.
    /// </summary>
    private void Assign(Device device, IPAddress address)
    {
        if (_byAddress.TryGetValue(address, out Device? holder) && !ReferenceEquals(holder, device))
        {
            holder.Addresses.Remove(address);

            if ((holder.Mac is null) && (holder.Addresses.Count == 0))
            {
                device.ConsoleName ??= holder.ConsoleName;
                if (holder.FirstSeenAt < device.FirstSeenAt)
                    device.FirstSeenAt = holder.FirstSeenAt;

                Seen(device, holder.LastSeenAt);
                _byId.Remove(holder.Id);
            }
        }

        _byAddress[address] = device;

        if ((device.Addresses.Count > 0) && device.Addresses[0].Equals(address))
            return;

        device.Addresses.Remove(address);
        device.Addresses.Insert(0, address);

        while (device.Addresses.Count > MaxAddresses)
        {
            IPAddress dropped = device.Addresses[^1];
            device.Addresses.RemoveAt(device.Addresses.Count - 1);

            if (_byAddress.TryGetValue(dropped, out Device? owner) && ReferenceEquals(owner, device))
                _byAddress.Remove(dropped);
        }

        _dirty = true;
    }

    private void Forget(DateTime now)
    {
        DateTime cutoff = now - ForgetAfter;
        List<Device> gone =
            [.. _byId.Values.Where(device => (device.ConsoleName is null) && (device.LastSeenAt < cutoff))];

        foreach (Device device in gone)
        {
            _byId.Remove(device.Id);

            if (device.Mac is MacAddress mac)
                _byMac.Remove(mac);

            foreach (IPAddress address in device.Addresses)
            {
                if (_byAddress.TryGetValue(address, out Device? holder) && ReferenceEquals(holder, device))
                    _byAddress.Remove(address);
            }

            _dirty = true;
        }
    }

    /// <summary>
    /// The devices whose name should be looked up, most recently seen first: those whose newest IPv4 address has no
    /// lookup yet, or a lookup older than <see cref="ReverseDnsAge"/>.
    /// </summary>
    private List<(Device Device, IPAddress Address)> ReverseLookupsDue(DateTime now)
    {
        List<(Device, IPAddress)> due = [];

        foreach (Device device in _byId.Values.OrderByDescending(static device => device.LastSeenAt))
        {
            IPAddress? address = device.Addresses.FirstOrDefault(
                static address => address.AddressFamily == AddressFamily.InterNetwork
            );

            if (address is null)
                continue;

            if (address.Equals(device.ReverseDnsAddress) && (device.ReverseDnsCheckedAt is DateTime checkedAt)
                && (now - checkedAt < ReverseDnsAge))
            {
                continue;
            }

            due.Add((device, address));
            if (due.Count == MaxReverseLookupsPerPoll)
                break;
        }

        return due;
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
            return;

        DeviceFile? file;
        try
        {
            await using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            file = await JsonSerializer.DeserializeAsync(stream, DevicesJson.Default.DeviceFile, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _log.Write("The device registry couldn't read " + _path + ", so it starts empty.", ex);
            return;
        }

        lock (_lock)
        {
            foreach (DeviceRecord record in file?.Devices ?? [])
            {
                if (Device.FromRecord(record) is not Device device || _byId.ContainsKey(device.Id))
                    continue;

                if (device.Mac is MacAddress mac && !_byMac.TryAdd(mac, device))
                    continue;

                _byId.Add(device.Id, device);

                foreach (IPAddress address in device.Addresses)
                    _byAddress.TryAdd(address, device);
            }
        }
    }

    /// <summary>Writes the devices through a temporary file when anything changed since the last save.</summary>
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            DeviceFile file;
            lock (_lock)
            {
                if (!_dirty)
                    return;

                file = new DeviceFile(
                    [.. _byId.Values.OrderBy(static d => d.Id, StringComparer.Ordinal).Select(static d => d.ToRecord())]
                );
                _dirty = false;
            }

            string temporary = _path + ".tmp";
            try
            {
                await using (FileStream stream = File.Create(temporary))
                {
                    await JsonSerializer.SerializeAsync(
                        stream,
                        file,
                        DevicesJson.Default.DeviceFile,
                        cancellationToken
                    );
                }

                File.Move(temporary, _path, true);
            }
            catch
            {
                lock (_lock)
                    _dirty = true;

                throw;
            }
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private sealed class Device
    {
        public Device(string id, MacAddress? mac, DateTime firstSeenAt, DateTime lastSeenAt)
        {
            Id = id;
            Mac = mac;
            FirstSeenAt = firstSeenAt;
            LastSeenAt = lastSeenAt;
        }

        public string Id { get; }

        public MacAddress? Mac { get; }

        public string? ConsoleName { get; set; }

        public string? DhcpName { get; set; }

        public string? ReverseDnsName { get; set; }

        /// <summary>The address <see cref="ReverseDnsName"/> was looked up for.</summary>
        public IPAddress? ReverseDnsAddress { get; set; }

        public DateTime? ReverseDnsCheckedAt { get; set; }

        public List<IPAddress> Addresses { get; } = [];

        public DateTime FirstSeenAt { get; set; }

        public DateTime LastSeenAt { get; set; }

        public DeviceView ToView(IReadOnlyList<DeviceLease> leases)
        {
            (string? name, DeviceNameSource source) = (ConsoleName, DhcpName, ReverseDnsName) switch
            {
                (string console, _, _) => (console, DeviceNameSource.Console),
                (null, string dhcp, _) => (dhcp, DeviceNameSource.Dhcp),
                (null, null, string reverse) => (reverse, DeviceNameSource.ReverseDns),
                _ => ((string?)null, DeviceNameSource.None),
            };

            DeviceLease? lease = null;
            if (Mac is MacAddress mac)
            {
                foreach (DeviceLease candidate in leases)
                {
                    if ((candidate.Mac == mac) && ((lease is null) || (candidate.ExpiresAt > lease.ExpiresAt)))
                        lease = candidate;
                }
            }

            return new DeviceView(Id, name, source, Mac, [.. Addresses], FirstSeenAt, LastSeenAt, lease);
        }

        public DeviceRecord ToRecord() =>
            new(
                Id,
                Mac?.ToString(),
                ConsoleName,
                DhcpName,
                ReverseDnsName,
                ReverseDnsAddress?.ToString(),
                ReverseDnsCheckedAt,
                [.. Addresses.Select(static address => address.ToString())],
                FirstSeenAt,
                LastSeenAt
            );

        /// <returns>The device, or null when the record is damaged.</returns>
        public static Device? FromRecord(DeviceRecord record)
        {
            if (string.IsNullOrEmpty(record.Id))
                return null;

            MacAddress? mac = null;
            if (record.Mac is string text)
            {
                if (!MacAddress.TryParse(text, out MacAddress parsed))
                    return null;

                mac = parsed;
            }

            Device device = new(record.Id, mac, record.FirstSeenAt, record.LastSeenAt)
            {
                ConsoleName = record.Name,
                DhcpName = record.DhcpName,
                ReverseDnsName = record.ReverseDnsName,
                ReverseDnsAddress = IPAddress.TryParse(record.ReverseDnsAddress, out IPAddress? lookedUp)
                    ? lookedUp
                    : null,
                ReverseDnsCheckedAt = record.ReverseDnsCheckedAt,
            };

            foreach (string address in record.Addresses ?? [])
            {
                if (IPAddress.TryParse(address, out IPAddress? parsed) && !device.Addresses.Contains(parsed))
                    device.Addresses.Add(parsed);
            }

            if ((mac is null) && (device.Addresses.Count == 0))
                return null;

            return device;
        }
    }
}

/// <summary>devices.json: every device the registry knows.</summary>
internal sealed record DeviceFile(IReadOnlyList<DeviceRecord>? Devices);

/// <summary>One device as devices.json stores it. <paramref name="Name"/> is the name the console gave it.</summary>
internal sealed record DeviceRecord(
    string Id,
    string? Mac,
    string? Name,
    string? DhcpName,
    string? ReverseDnsName,
    string? ReverseDnsAddress,
    DateTime? ReverseDnsCheckedAt,
    IReadOnlyList<string>? Addresses,
    DateTime FirstSeenAt,
    DateTime LastSeenAt
);
