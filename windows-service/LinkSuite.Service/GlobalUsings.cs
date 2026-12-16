// Explicit global usings this project actually needs.
//
// Why this file exists: enabling both <UseWindowsForms> and <UseWPF> (added so ZoomAutomation.cs
// can use System.Windows.Automation to click real Zoom UI buttons) changes which implicit-usings
// convention list the .NET SDK applies, and - confirmed by the actual build failure, not just
// reading docs - it drops System.IO (Stream, MemoryStream, FileStream, SeekOrigin etc. - CS0246
// "The type or namespace name 'Stream' could not be found" across most of Core/ and Handlers/) and
// also drops System.Windows.Forms (NotifyIcon, Application, MessageBox etc. in Program.cs and Ui/ -
// none of those files had an explicit "using System.Windows.Forms;" either, since it used to come
// in implicitly). Restoring both here, in one place, gets back to the same effective set of
// implicit usings the project had before UseWPF was added, instead of adding a using line to every
// affected file.
global using System.IO;
global using System.Windows.Forms;
