// review-queue.exe. Output is Unicode to a console and UTF-8 when redirected (see ConsoleText).
return ReviewQueueTool.Cli.Run(args, new ReviewQueueTool.CliHost { Out = WinBackground.ConsoleText.Out, Err = WinBackground.ConsoleText.Error });
