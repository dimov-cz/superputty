using System;
using System.Linq;
using SuperPutty.Data;
using log4net;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SuperPutty.Utils
{
    public class PuttyStartInfo
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(PuttyStartInfo));

        private static readonly Regex regExEnvVars = new Regex(@"(%\w+%)");

        public static String GetExecutable(SessionData session)
        {
            switch (session.Proto)
            {
                case ConnectionProtocol.Mintty:
                    return ResolveMinttyExe();

                case ConnectionProtocol.VNC:
                    return TryParseEnvVars(SuperPuTTY.Settings.VNCExe);

                case ConnectionProtocol.RDP:
                    return TryParseEnvVars(SuperPuTTY.Settings.RDPExe);

                case ConnectionProtocol.WSL:
                    return Environment.ExpandEnvironmentVariables("%systemroot%\\system32\\wsl.exe");

                // Win11 routes cmd / powershell to Windows Terminal, which renders in
                // a separate process — we'd have no HWND to reparent. Host them inside
                // mintty so SuperPutty can embed mintty's own window like the existing
                // Mintty protocol does.
                case ConnectionProtocol.WINCMD:
                case ConnectionProtocol.PS:
                    return ResolveMinttyExe();

                default:
                    return TryParseEnvVars(SuperPuTTY.Settings.PuttyExe);
            }
        }

        public PuttyStartInfo(SessionData session)
        {
            string argsToLog = null;

            this.Executable = GetExecutable(session);

            if (session.Proto == ConnectionProtocol.Cygterm)
            {
                CygtermStartInfo cyg = new CygtermStartInfo(session);
                this.Args = cyg.Args;
                this.WorkingDir = cyg.StartingDir;
            }
            else if (session.Proto == ConnectionProtocol.Mintty)
            {
                MinttyStartInfo mintty = new MinttyStartInfo(session);
                this.Args = mintty.Args;
                this.WorkingDir = mintty.StartingDir;
            }
            else if (session.Proto == ConnectionProtocol.VNC)
            {
                VNCStartInfo vnc = new VNCStartInfo(session);
                this.Args = vnc.Args;
                this.WorkingDir = vnc.StartingDir;
            }
            else if (session.Proto == ConnectionProtocol.RDP)
            {
                RDPStartInfo rdp = new RDPStartInfo(session, this.Executable);
                this.Args = rdp.Args;
                this.WorkingDir = rdp.StartingDir;
            }
            else if (session.Proto == ConnectionProtocol.WINCMD)
            {
                WCMDStartInfo wcmd = new WCMDStartInfo(session);
                // Pass the absolute path so mintty's -e doesn't rely on its POSIX PATH
                // resolving cmd.exe (it usually does because Git for Windows inherits
                // Windows PATH, but it's better to be explicit and match the PS branch).
                this.Args = BuildMinttyArgs(Environment.ExpandEnvironmentVariables(
                                                "%systemroot%\\system32\\cmd.exe"),
                                            wcmd.Args);
                this.WorkingDir = wcmd.StartingDir;
            }
            else if (session.Proto == ConnectionProtocol.PS)
            {
                PSStartInfo ps = new PSStartInfo(session);
                this.Args = BuildMinttyArgs(Environment.ExpandEnvironmentVariables(
                                                "%systemroot%\\system32\\windowspowershell\\v1.0\\powershell.exe"),
                                            ps.Args);
                this.WorkingDir = ps.StartingDir;
            }
            else if (session.Proto == ConnectionProtocol.WSL)
            {
                WSLStartInfo ps = new WSLStartInfo(session);
                this.Args = ps.Args;
                this.WorkingDir = ps.StartingDir;
            }
            else
            {
                this.Args = MakeArgs(session, true);
                argsToLog = MakeArgs(session, false);
            }

            // attempt to parse env vars — but skip for mintty-routed WINCMD/PS: their
            // args are an already-composed command line that includes a fully resolved
            // shell path and the user's extraArgs. Re-running env expansion here would
            // surface %FOO% inside extraArgs as an injection vector (set FOO to '& evil'
            // and you escape past the intended command boundary).
            bool skipArgsEnvExpansion = session.Proto == ConnectionProtocol.WINCMD
                                        || session.Proto == ConnectionProtocol.PS;
            if (!skipArgsEnvExpansion && this.Args.Contains('%'))
            {
                this.Args = TryParseEnvVars(this.Args);
            }

            Log.InfoFormat("Putty Args: '{0}'", argsToLog ?? this.Args);
        }

        // Returns the configured mintty path if it exists; otherwise probes common
        // install locations (Git for Windows, MSYS2, Cygwin). Falls back to the raw
        // configured value so existing "not found" diagnostics still fire if nothing
        // turns up. Logs a warning when an explicit config is overridden by autodetect
        // so the user has a breadcrumb if sessions silently pick up a different shell.
        static string ResolveMinttyExe()
        {
            string configured = SuperPuTTY.Settings.MinttyExe;
            string expanded = string.IsNullOrEmpty(configured) ? null : TryParseEnvVars(configured);
            if (expanded != null && File.Exists(expanded)) return expanded;
            if (expanded != null)
            {
                Log.WarnFormat("Configured MinttyExe '{0}' does not exist; falling back to autodetect", expanded);
            }
            string detected = MinttyLocator.FindInstalled();
            if (detected == null && expanded == null)
            {
                Log.Warn("No MinttyExe configured and none of the known install paths exist (Git for Windows, MSYS2, Cygwin)");
            }
            return detected ?? expanded ?? string.Empty;
        }

        // mintty: everything after -e becomes the spawned program's argv. The program
        // path is quoted using the Windows CommandLineToArgvW rules (backslashes before
        // embedded quotes are doubled; quotes are escaped). extraArgs is passed through
        // unchanged — callers are responsible for valid command-line text.
        static string BuildMinttyArgs(string program, string extraArgs)
        {
            string args = "--nodaemon -e " + QuoteCommandLineArg(program);
            if (!string.IsNullOrEmpty(extraArgs))
            {
                args += " " + extraArgs;
            }
            return args;
        }

        // Implements the canonical Win32 CommandLineToArgvW quoting: wrap in quotes
        // when the arg contains whitespace or a quote, double-escape backslashes that
        // immediately precede a quote, and double any trailing backslashes before the
        // closing quote.
        internal static string QuoteCommandLineArg(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";

            bool needsQuotes = false;
            for (int i = 0; i < arg.Length; i++)
            {
                if (char.IsWhiteSpace(arg[i]) || arg[i] == '"')
                {
                    needsQuotes = true;
                    break;
                }
            }
            if (!needsQuotes) return arg;

            var sb = new StringBuilder(arg.Length + 8);
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0) sb.Append('\\', backslashes);
                    sb.Append(c);
                    backslashes = 0;
                }
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        static string MakeArgs(SessionData session, bool includePassword)
        {
            if (!String.IsNullOrEmpty(session.Password) && includePassword && !SuperPuTTY.Settings.AllowPlainTextPuttyPasswordArg)
                Log.Warn("SuperPuTTY is set to NOT allow the use of the -pw <password> argument, this can be overriden in Tools -> Options -> GUI");

            string args = "-" + session.Proto.ToString().ToLower() + " ";
            args += !String.IsNullOrEmpty(session.Password) && session.Password.Length > 0 && SuperPuTTY.Settings.AllowPlainTextPuttyPasswordArg 
                ? "-pw " + (includePassword ? session.Password : "XXXXX") + " " 
                : "";
            args += "-P " + session.Port + " ";
            args += !String.IsNullOrEmpty(session.PuttySession) ? "-load \"" + session.PuttySession + "\" " : "";

            args += !String.IsNullOrEmpty(SuperPuTTY.Settings.PuttyDefaultParameters) ? SuperPuTTY.Settings.PuttyDefaultParameters + " " : "";

            //If extra args contains the password, delete it (it's in session.password)
            string extraArgs = CommandLineOptions.replacePassword(session.ExtraArgs,"");            
            args += !String.IsNullOrEmpty(extraArgs) ? extraArgs + " " : "";
            args += !String.IsNullOrEmpty(session.Username) && session.Username.Length > 0 ? " -l " + session.Username + " " : "";
            args += session.Host;

            return args;
        }

        static string TryParseEnvVars(string args)
        {
            string result = args;
            try
            {
                result = regExEnvVars.Replace(
                    args,
                    m =>
                    {
                        string name = m.Value.Trim('%');
                        return Environment.GetEnvironmentVariable(name) ?? m.Value;
                    });
            }
            catch(Exception ex)
            {
                Log.Warn("Could not parse env vars in args", ex);
            }
            return result;
        }

        /// <summary>
        /// Start of standalone putty process
        /// </summary>
        public void StartStandalone()
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = this.Executable,
                Arguments = this.Args
            };
            if (this.WorkingDir != null && Directory.Exists(this.WorkingDir))
            {
                startInfo.WorkingDirectory = this.WorkingDir;
            }
            Process.Start(startInfo);
        }

        public SessionData Session { get; private set; }

        public string Args { get; private set; }
        public string WorkingDir { get; private set; }
        public string Executable { get; private set; }

    }
}
