using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace MeetingMinutesAssistant;

internal static class WordExporter
{
    public static void Save(MeetingSnapshot meeting) => LocalFiles.Replace(meeting.Info.DocumentPath, temp =>
    {
        using var file = WordprocessingDocument.Create(temp, WordprocessingDocumentType.Document);
        var title = meeting.Info.Title.EndsWith("纪要") ? meeting.Info.Title : meeting.Info.Title + "纪要";
        file.PackageProperties.Title = XmlText(title);
        var main = file.AddMainDocumentPart();
        main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(
            Style("Normal", "正文", "24"),
            Style("Title", "标题", "38", after: "200", bold: true, keepNext: true),
            Style("Heading1", "标题 1", "30", before: "260", bold: true, keepNext: true, heading: true),
            Style("MeetingLabel", "记录信息", "21", before: "80", after: "45", keepNext: true));
        main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
            new AbstractNum(new MultiLevelType { Val = MultiLevelValues.SingleLevel },
                new Level(
                    new StartNumberingValue { Val = 1 },
                    new NumberingFormat { Val = NumberFormatValues.Bullet },
                    new LevelText { Val = "•" },
                    new LevelJustification { Val = LevelJustificationValues.Left },
                    new PreviousParagraphProperties(new Indentation { Left = "430", Hanging = "230" }))
                { LevelIndex = 0 })
            { AbstractNumberId = 1 },
            new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 });

        var body = new Body(Paragraph("Title", title));
        var timeLabel = meeting.Info.ImportedDurationMs is not null ? "导入时间" : "开始时间";
        body.Append(Paragraph("Normal", $"{timeLabel}  {meeting.Info.StartedAt:yyyy-MM-dd HH:mm:ss}"));
        if (meeting.Info.DurationMs is { } durationMs)
        {
            var duration = ClipId.FormatTime(durationMs);
            var endLabel = meeting.Info.EndedAt is { } end ? $"结束时间  {end:yyyy-MM-dd HH:mm:ss}    " : "";
            body.Append(Paragraph("Normal", $"{endLabel}时长  {duration}"));
        }
        if (meeting.Info.RecordingNotice is { } notice)
            body.Append(Paragraph("Normal", notice));

        if (meeting.Minutes is { } minutes)
        {
            if (minutes.IsPartial)
                body.Append(Paragraph("Normal", "部分纪要，详见「未纳入纪要的录音」。"));
            foreach (var section in minutes.Sections())
            {
                body.Append(Paragraph("Heading1", section.Heading));
                var lines = section.Lines.Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
                if (lines.Length == 0)
                    body.Append(Paragraph("Normal", "未记录"));
                foreach (var line in lines)
                    body.Append(Paragraph("Normal", line, section.IsList));
            }
        }
        else
        {
            var note = meeting.Pending.Count > 0
                ? $"待处理：{meeting.Pending.Count} 段音频尚未转写。"
                : meeting.Transcript.Count > 0 ? "待处理：会议纪要尚未生成。" : "未识别到发言。";
            body.Append(Paragraph("Normal", note));
        }

        if (meeting.Transcript.Count > 0)
        {
            body.Append(Paragraph("Heading1", "转写记录"));
            foreach (var line in meeting.Transcript)
            {
                body.Append(Paragraph("MeetingLabel", $"{line.Time}    {line.Source}"));
                body.Append(Paragraph("Normal", line.Text));
            }
        }

        body.Append(new SectionProperties(
            new PageSize { Width = 11906, Height = 16838 },
            new PageMargin { Top = 1440, Right = 1440, Bottom = 1440, Left = 1440 }));
        main.Document = new Document(body);
    });

    private static Style Style(string id, string name, string size, string before = "0", string after = "120",
        bool bold = false, bool keepNext = false, bool heading = false)
    {
        var style = new Style { Type = StyleValues.Paragraph, StyleId = id, Default = id == "Normal" };
        style.Append(new StyleName { Val = name });
        if (id != "Normal")
            style.Append(new BasedOn { Val = "Normal" }, new NextParagraphStyle { Val = "Normal" });
        if (id is "Title" or "Heading1")
            style.Append(new PrimaryStyle());
        var paragraph = new StyleParagraphProperties();
        if (keepNext)
            paragraph.Append(new KeepNext(), new KeepLines());
        paragraph.Append(new SpacingBetweenLines { Before = before, After = after, Line = "264", LineRule = LineSpacingRuleValues.Auto });
        if (heading)
            paragraph.Append(new OutlineLevel { Val = 0 });
        var run = new StyleRunProperties(new RunFonts
        {
            Ascii = "Times New Roman", HighAnsi = "Times New Roman", EastAsia = "宋体", ComplexScript = "Times New Roman"
        });
        if (bold)
            run.Append(new Bold());
        run.Append(new Color { Val = "000000" }, new FontSize { Val = size }, new FontSizeComplexScript { Val = size });
        style.Append(paragraph, run);
        return style;
    }

    private static Paragraph Paragraph(string style, string text, bool bullet = false)
    {
        var properties = new ParagraphProperties(new ParagraphStyleId { Val = style });
        if (bullet)
            properties.Append(new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 1 }));

        var run = new Run();
        foreach (var line in XmlText(text).ReplaceLineEndings("\n").Split('\n'))
        {
            if (run.HasChildren)
                run.Append(new Break());
            run.Append(new Text(line) { Space = SpaceProcessingModeValues.Preserve });
        }
        return new Paragraph(properties, run);
    }

    private static string XmlText(string text)
    {
        var valid = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is 9 or 10 or 13 or (>= 0x20 and <= 0xD7FF) or (>= 0xE000 and <= 0xFFFD) or >= 0x10000)
                valid.Append(rune.ToString());
        }
        return valid.ToString();
    }
}
