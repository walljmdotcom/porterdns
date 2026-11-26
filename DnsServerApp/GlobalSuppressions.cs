using System.Diagnostics.CodeAnalysis;

[assembly: SuppressMessage("Globalization", "CA1303:Do not pass literals as localized parameters", Justification = "The server's console output is English only; nothing in it is localized.", Scope = "member", Target = "~M:DnsServerApp.Program.Main(System.String[])~System.Threading.Tasks.Task")]
[assembly: SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "A restart disposes each service before making the next, and the finally disposes the last; the analyzer loses track of the loop variable.", Scope = "member", Target = "~M:DnsServerApp.Program.Main(System.String[])~System.Threading.Tasks.Task")]
[assembly: SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Main's last catch prints any start or run failure to the console before the finally stops the server.", Scope = "member", Target = "~M:DnsServerApp.Program.Main(System.String[])~System.Threading.Tasks.Task")]
