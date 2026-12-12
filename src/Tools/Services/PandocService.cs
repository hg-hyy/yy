using Core.Interfaces;
using Core.Services;
using System.Diagnostics;
using System.IO;

namespace Tools.Services;

public class PandocService
{

    public string _pandocPath;

    private IStorageService _localStorageService;
    public PandocService(IStorageService localStorageService)
    {
        _localStorageService = localStorageService;

        _pandocPath = Path.Combine(_localStorageService.AppDataRoot, "pandoc", "pandoc.exe");
    }

    public void RunPandoc(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _pandocPath,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi);
        process.WaitForExit();

        var error = process.StandardError.ReadToEnd();
        if (!string.IsNullOrEmpty(error))
            throw new Exception(error);
    }

    public string WordToMarkdown(string docxPath)
    {
        string mdPath = Path.ChangeExtension(docxPath, ".md");
        RunPandoc($"\"{docxPath}\" -t markdown -o \"{mdPath}\"");
        return File.ReadAllText(mdPath);
    }

    public void MarkdownToWord(string mdPath, string template)
    {
        string wordPath = Path.ChangeExtension(mdPath, ".docx");
        RunPandoc($"\"{mdPath}\" -o \"{wordPath}\" --reference-doc=\"{template}\"");
    }

    public void MarkdownToPdf(string mdPath)
    {
        string pdfPath = Path.ChangeExtension(mdPath, ".pdf");
        RunPandoc($"\"{mdPath}\" -o \"{pdfPath}\"");

    }

    public void MarkdownTextToWord(string mdPath)
    {

        string wordPath = Path.ChangeExtension(mdPath, ".docx");
        RunPandoc($"-f markdown -o \"{wordPath}\"");

    }
}
