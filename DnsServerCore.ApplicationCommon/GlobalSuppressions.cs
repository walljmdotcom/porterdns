using System.Diagnostics.CodeAnalysis;

[assembly: SuppressMessage("Design", "CA1008:Enums should have zero value", Justification = "Upstream's public enum in the app interface library; adding a member is an API change.", Scope = "type", Target = "~T:DnsServerCore.ApplicationCommon.DnsServerResponseType")]
[assembly: SuppressMessage("Design", "CA1028:Enum Storage should be Int32", Justification = "Upstream's public enum in the app interface library; changing its underlying type is an API change.", Scope = "type", Target = "~T:DnsServerCore.ApplicationCommon.DnsServerResponseType")]
