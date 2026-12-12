using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
try {
    var sid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
    Console.WriteLine("sid: " + (sid?.Value ?? "NULL"));
    var rule = new MutexAccessRule(sid, MutexRights.FullControl, AccessControlType.Allow);
    Console.WriteLine("rule: ok");
    var sec = new MutexSecurity();
    sec.AddAccessRule(rule);
    var m = MutexAcl.Create(false, "Global\\TestMutexXYZ123", out _, sec);
    Console.WriteLine("mutex: " + (m == null ? "null (expected non-elevated)" : "created"));
} catch (Exception ex) { Console.WriteLine("FAIL: " + ex); }
