// review-queue.exe. Output is Unicode to a console and UTF-8 when redirected (see ConsoleText); standard input is
// read as UTF-8 (not the console's code page), so fields piped in by a script keep any character (0.1.1).
using var input = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false));
return ReviewQueueTool.Cli.Run(args, new ReviewQueueTool.CliHost { Out = WinBackground.ConsoleText.Out, Err = WinBackground.ConsoleText.Error, In = input });
