using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;

namespace CncRemoteServer
{
    // Dynamic lightweight OPC UA client bridge using 2DCutAhead2.0's own OpcUaHelper.dll (zero extra install!)
    // Safely degrades & falls back to direct UI mode whenever OPC UA is disabled or unavailable.
    public static class OpcUaBridge
    {
        private static readonly object OpcLock = new object();
        private static bool _resolverHooked = false;
        private static Assembly _opcHelperAsm = null;
        private static object _client = null;
        private static string _connectedUrl = "";
        private static string _lastError = "";

        private const string RaytoolsDir = @"C:\RaytoolSoftware\2DCutAhead2.0";

        public static bool IsConnected
        {
            get
            {
                lock (OpcLock)
                {
                    if (_client == null) return false;
                    try
                    {
                        PropertyInfo p = _client.GetType().GetProperty("Connected");
                        return p != null && Convert.ToBoolean(p.GetValue(_client, null));
                    }
                    catch { return false; }
                }
            }
        }

        public static string LastError { get { lock (OpcLock) { return _lastError; } } }

        private static void EnsureResolver()
        {
            if (_resolverHooked) return;
            _resolverHooked = true;
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs e)
            {
                try
                {
                    string name = new AssemblyName(e.Name).Name;
                    string p = Path.Combine(RaytoolsDir, name + ".dll");
                    if (File.Exists(p)) return Assembly.LoadFrom(p);
                }
                catch { }
                return null;
            };
        }

        private static bool EnsureConnectedUnsafe(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) url = "opc.tcp://127.0.0.1:4840/EMServer";
            if (_client != null && _connectedUrl == url && IsConnected) return true;

            DisconnectUnsafe();
            EnsureResolver();

            string helperPath = Path.Combine(RaytoolsDir, "OpcUaHelper.dll");
            if (!File.Exists(helperPath))
            {
                _lastError = "Không tìm thấy OpcUaHelper.dll trong thư mục 2DCutAhead2.0";
                return false;
            }

            try
            {
                if (_opcHelperAsm == null) _opcHelperAsm = Assembly.LoadFrom(helperPath);
                Type clientType = _opcHelperAsm.GetType("OpcUaHelper.OpcUaClient");
                if (clientType == null) { _lastError = "Không tải được OpcUaClient"; return false; }

                object cli = Activator.CreateInstance(clientType);
                PropertyInfo pSec = clientType.GetProperty("UseSecurity");
                if (pSec != null) pSec.SetValue(cli, false, null);

                MethodInfo mConn = clientType.GetMethod("ConnectServer", new Type[] { typeof(string) });
                if (mConn == null) { _lastError = "Không thấy hàm ConnectServer"; return false; }

                object taskObj = mConn.Invoke(cli, new object[] { url });
                Task t = taskObj as Task;
                if (t != null)
                {
                    if (!t.Wait(2500))
                    {
                        _lastError = "Hết thời gian kết nối OPC UA (" + url + ")";
                        return false;
                    }
                    if (t.IsFaulted && t.Exception != null)
                    {
                        _lastError = t.Exception.InnerException != null ? t.Exception.InnerException.Message : t.Exception.Message;
                        return false;
                    }
                }

                _client = cli;
                _connectedUrl = url;
                _lastError = "";
                Console.WriteLine("[OPCUA] Connected to " + url);
                return true;
            }
            catch (Exception ex)
            {
                Exception inner = ex.InnerException ?? ex;
                _lastError = inner.Message;
                _client = null;
                return false;
            }
        }

        private static void DisconnectUnsafe()
        {
            if (_client != null)
            {
                try
                {
                    MethodInfo m = _client.GetType().GetMethod("Disconnect");
                    if (m != null) m.Invoke(_client, null);
                }
                catch { }
                _client = null;
                _connectedUrl = "";
            }
        }

        public static Dictionary<string, object> TestConnection(string url)
        {
            lock (OpcLock)
            {
                bool ok = EnsureConnectedUnsafe(url);
                return new Dictionary<string, object>
                {
                    { "ok", ok },
                    { "url", url },
                    { "connected", ok },
                    { "message", ok ? ("Kết nối OPC UA thành công (" + url + ")") : ("Chưa kết nối được OPC UA: " + _lastError) }
                };
            }
        }

        private static bool WriteGenericNodeUnsafe<T>(string nodeId, T value)
        {
            if (_client == null) return false;
            try
            {
                MethodInfo[] methods = _client.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance);
                foreach (MethodInfo m in methods)
                {
                    if (m.Name == "WriteNode" && m.IsGenericMethodDefinition)
                    {
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length == 2 && ps[0].ParameterType == typeof(string))
                        {
                            MethodInfo gm = m.MakeGenericMethod(typeof(T));
                            object res = gm.Invoke(_client, new object[] { nodeId, value });
                            return Convert.ToBoolean(res);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _lastError = (ex.InnerException ?? ex).Message;
            }
            return false;
        }

        public static bool TrySendBoolCommand(string url, string nodeShortName, out string err)
        {
            err = "";
            lock (OpcLock)
            {
                if (!EnsureConnectedUnsafe(url)) { err = _lastError; return false; }
                // EMOpcUaServer registers write nodes under /EMPower/Write/<name> (try ns=2 first, then ns=1)
                string[] candidates = new string[]
                {
                    "ns=2;s=/EMPower/Write/" + nodeShortName,
                    "ns=2;s=" + nodeShortName,
                    "ns=1;s=/EMPower/Write/" + nodeShortName
                };
                foreach (string nid in candidates)
                {
                    if (WriteGenericNodeUnsafe<bool>(nid, true))
                    {
                        Console.WriteLine("[OPCUA] Wrote " + nid + " = true");
                        return true;
                    }
                }
                err = string.IsNullOrEmpty(_lastError) ? ("Không ghi được node " + nodeShortName) : _lastError;
                return false;
            }
        }

        public static bool TryLoadFileUrl(string url, string httpDownloadUrl, out string err)
        {
            err = "";
            lock (OpcLock)
            {
                if (!EnsureConnectedUnsafe(url)) { err = _lastError; return false; }
                string[] candidates = new string[]
                {
                    "ns=2;s=/EMPower/Write/strFilePath",
                    "ns=2;s=strFilePath",
                    "ns=1;s=/EMPower/Write/strFilePath"
                };
                foreach (string nid in candidates)
                {
                    if (WriteGenericNodeUnsafe<string>(nid, httpDownloadUrl))
                    {
                        Console.WriteLine("[OPCUA] Loaded file via " + nid + " -> " + httpDownloadUrl);
                        return true;
                    }
                }
                err = string.IsNullOrEmpty(_lastError) ? "Không ghi được node strFilePath" : _lastError;
                return false;
            }
        }
    }
}
