using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
using Thesis.Schema;

namespace Thesis.Host;

public sealed class WpsComAutomationHost
{
    private static readonly string[] WpsProgIds =
    [
        "KWps.Application",
        "KWPS.Application.9",
        "Wps.Application",
        "WPS.Application"
    ];

    private static readonly string[] WordProgIds =
    [
        "Word.Application"
    ];

    public static IReadOnlyList<string> GetCandidateProgIds(string? requestedHost, string? explicitProgId = null)
    {
        var normalized = NormalizeHost(requestedHost);
        return EnumerateCandidateProgIds(normalized, explicitProgId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool IsHostRegistered(string? requestedHost, string? explicitProgId, out IReadOnlyList<string> checkedProgIds)
    {
        checkedProgIds = GetCandidateProgIds(requestedHost, explicitProgId);
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        foreach (var progId in checkedProgIds)
        {
            if (Type.GetTypeFromProgID(progId, throwOnError: false) is not null)
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> FindRegisteredProgIds(string? requestedHost = "auto", string? explicitProgId = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var registered = new List<string>();
        foreach (var progId in GetCandidateProgIds(requestedHost, explicitProgId))
        {
            if (Type.GetTypeFromProgID(progId, throwOnError: false) is not null)
            {
                registered.Add(progId);
            }
        }

        return registered;
    }

    public HostApplicationReport FinalizeDocument(string documentPath, HostApplicationOptions options)
    {
        return ExecuteWithHost(
            documentPath,
            options,
            action: "finalize",
            executed: true,
            readOnly: false,
            failureVerb: "finalizing the document",
            work: (document, report) =>
            {
                // Word opens Visible:false documents without an active pagination window.
                // Activating that document computes Range.Information while the application stays hidden.
                document.Activate();
                dynamic? activeWindow = null;
                dynamic? view = null;
                try
                {
                    activeWindow = document.ActiveWindow;
                    view = activeWindow.View;
                    TrySet(view, "Type", 3);
                }
                catch (Exception ex) when (ex is COMException or RuntimeBinderException)
                {
                }
                finally
                {
                    ReleaseComObject(view);
                    ReleaseComObject(activeWindow);
                }

                if (options.UpdateFields)
                {
                    UpdateFields(document);
                    report.Steps.Add(Step("updateFields", "applied", "Fields were updated through the COM host."));
                }
                else
                {
                    report.Steps.Add(Step("updateFields", "skipped", "Field update was disabled."));
                }

                if (options.UpdateTableOfContents)
                {
                    UpdateTablesOfContents(document);
                    report.Steps.Add(Step("updateTableOfContents", "applied", "Tables of contents were refreshed through the COM host."));
                }
                else
                {
                    report.Steps.Add(Step("updateTableOfContents", "skipped", "TOC update was disabled."));
                }

                if (options.Repaginate)
                {
                    Repaginate(document);
                    report.Steps.Add(Step("repaginate", "applied", "The document was repaginated by the COM host."));
                }
                else
                {
                    report.Steps.Add(Step("repaginate", "skipped", "Repagination was disabled."));
                }

                if (options.Save)
                {
                    if (options.OutputDocumentPath is string converted)
                    {
                        try { document.SaveAs2(Path.GetFullPath(converted), 12); }
                        catch (RuntimeBinderException) { document.SaveAs(Path.GetFullPath(converted), 12); }
                    }
                    else document.Save();
                    report.Steps.Add(Step("save", "applied", "The document was saved after host finalization."));
                }
                else
                {
                    report.Steps.Add(Step("save", "skipped", "Saving was disabled."));
                }

                if (options.PdfPath is not null)
                {
                    var pdf = Path.GetFullPath(options.PdfPath);
                    Directory.CreateDirectory(Path.GetDirectoryName(pdf)!);
                    document.ExportAsFixedFormat(pdf, 17);
                    if (!File.Exists(pdf) || new FileInfo(pdf).Length == 0) throw new IOException("The COM host produced no PDF.");
                    report.Steps.Add(Step("exportPdf", "applied", "PDF was exported by the same host that finalized the DOCX."));
                }

                report.Layout = ReadLayoutMetrics(document);
                ReadBookmarkPages(document, report);
            });
    }

    public HostApplicationReport ValidateLayout(string documentPath, HostApplicationOptions options)
    {
        return ExecuteWithHost(
            documentPath,
            options,
            action: "validate",
            executed: false,
            readOnly: true,
            failureVerb: "validating layout",
            work: (document, report) =>
            {
                Repaginate(document);
                report.Layout = ReadLayoutMetrics(document);
                report.Steps.Add(Step("layoutMetrics", "applied", "Layout metrics were read from the COM host."));
            });
    }

    private static HostApplicationReport ExecuteWithHost(
        string documentPath,
        HostApplicationOptions options,
        string action,
        bool executed,
        bool readOnly,
        string failureVerb,
        Action<dynamic, HostApplicationReport> work)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentPath);
        ArgumentNullException.ThrowIfNull(options);

        var fullPath = Path.GetFullPath(documentPath);
        if (!File.Exists(fullPath))
        {
            throw new HostApplicationException("document_missing", $"Document not found: {fullPath}");
        }

        var host = ResolveHost(options);
        var report = NewReport(action, fullPath, host, executed);

        dynamic? application = null;
        dynamic? document = null;
        var hasExistingDocuments = false;
        int? originalAlerts = null;
        try
        {
            application = CreateApplication(host);
            originalAlerts = TryReadInt(() => application.DisplayAlerts);
            hasExistingDocuments = GetOpenDocumentCount(application) > 0;
            if (!hasExistingDocuments) TrySet(application, "Visible", options.Visible);
            TrySet(application, "DisplayAlerts", 0);

            document = OpenDocument(application, fullPath, options.Visible, readOnly);
            work(document, report);
            return report;
        }
        catch (COMException ex)
        {
            throw new HostApplicationException("host_application_failed", $"The COM host failed while {failureVerb}: {ex.Message}", ex);
        }
        catch (RuntimeBinderException ex)
        {
            throw new HostApplicationException("host_application_failed", $"The COM host did not expose a required Word-compatible automation member: {ex.Message}", ex);
        }
        finally
        {
            AddCloseDocumentStep(report, document, saveChanges: false, keepOpen: options.KeepOpen);
            if (application is not null && originalAlerts.HasValue) TrySet(application, "DisplayAlerts", originalAlerts.Value);
            if (!options.KeepOpen && !hasExistingDocuments && HasNoOpenDocuments(application))
            {
                AddQuitApplicationStep(report, application);
            }
            else
            {
                report.Steps.Add(Step("quitApplication", "skipped", "Host application was left open for existing documents or keepOpen."));
            }

            ReleaseComObject(document);
            ReleaseComObject(application);
        }
    }

    private static int GetOpenDocumentCount(dynamic application)
    {
        dynamic? documents = null;
        try
        {
            documents = application.Documents;
            return Convert.ToInt32(documents.Count);
        }
        finally
        {
            ReleaseComObject(documents);
        }
    }

    private static bool HasNoOpenDocuments(object? application)
    {
        if (application is null) return false;
        try { return GetOpenDocumentCount((dynamic)application) == 0; }
        catch (COMException) { return false; }
        catch (RuntimeBinderException) { return false; }
    }

    private static int ReadPageInformation(dynamic range, int kind)
    {
        try
        {
            var page = Convert.ToInt32(range.Information(kind));
            if (page > 0) return page;
        }
        catch (Exception ex) when (ex is COMException or RuntimeBinderException) { }
        var indexed = Convert.ToInt32(range.Information[kind]);
        if (indexed < 1) throw new HostApplicationException("host_page_information_invalid", "Office returned an invalid bookmark page number.");
        return indexed;
    }

    private static void ReadBookmarkPages(dynamic document, HostApplicationReport report)
    {
        dynamic? bookmarks = null;
        try
        {
            bookmarks = document.Bookmarks;
            foreach (dynamic bookmark in bookmarks)
            {
                dynamic? range = null;
                try
                {
                    string name = bookmark.Name;
                    if (name.StartsWith("thesis_target_", StringComparison.Ordinal)) name = name.Replace("thesis_target_", "thesis_heading_", StringComparison.Ordinal);
                    else if (!name.StartsWith("thesis_heading_", StringComparison.Ordinal)) continue;
                    range = bookmark.Range;
                    report.BookmarkPages[name] = new HostBookmarkPage
                    {
                        PhysicalPage = ReadPageInformation(range, 3),
                        AdjustedPage = ReadPageInformation(range, 1)
                    };
                }
                finally
                {
                    ReleaseComObject(range);
                    ReleaseComObject(bookmark);
                }
            }
        }
        finally
        {
            ReleaseComObject(bookmarks);
        }
    }

    private static ResolvedHost ResolveHost(HostApplicationOptions options)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new HostApplicationException("host_application_unsupported_os", "WPS/Word COM automation is only available on Windows.");
        }

        var requestedHost = NormalizeHost(options.RequestedHost);
        var progIds = GetCandidateProgIds(requestedHost, options.ProgId);
        foreach (var progId in progIds)
        {
            var type = Type.GetTypeFromProgID(progId, throwOnError: false);
            if (type is not null)
            {
                return new ResolvedHost(requestedHost, progId, type);
            }
        }

        throw new HostApplicationException(
            "host_application_unavailable",
            $"No Word-compatible COM host is registered for '{requestedHost}'. Tried: {string.Join(", ", progIds)}.");
    }

    private static string NormalizeHost(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? "wps"
            : value.Trim().ToLowerInvariant();
    }

    private static IEnumerable<string> EnumerateCandidateProgIds(string requestedHost, string? explicitProgId)
    {
        if (!string.IsNullOrWhiteSpace(explicitProgId))
        {
            yield return explicitProgId.Trim();
            yield break;
        }

        var environmentProgId = Environment.GetEnvironmentVariable("THESIS_WPS_PROGID");
        if (!string.IsNullOrWhiteSpace(environmentProgId)
            && requestedHost is "wps" or "auto")
        {
            yield return environmentProgId.Trim();
        }

        if (requestedHost is "wps")
        {
            foreach (var progId in WpsProgIds) yield return progId;
            yield break;
        }

        if (requestedHost is "word")
        {
            foreach (var progId in WordProgIds) yield return progId;
            yield break;
        }

        if (requestedHost is "auto")
        {
            foreach (var progId in WpsProgIds.Concat(WordProgIds)) yield return progId;
            yield break;
        }

        yield return requestedHost;
    }

    private static dynamic CreateApplication(ResolvedHost host)
    {
        try
        {
            return Activator.CreateInstance(host.ApplicationType)
                ?? throw new HostApplicationException("host_application_unavailable", $"Unable to create COM application: {host.ProgId}");
        }
        catch (COMException ex)
        {
            throw new HostApplicationException("host_application_unavailable", $"Unable to create COM application '{host.ProgId}': {ex.Message}", ex);
        }
    }

    private static dynamic OpenDocument(dynamic application, string documentPath, bool visible, bool readOnly = false)
    {
        dynamic? documents = null;
        try
        {
            documents = application.Documents;
            try
            {
                return documents.Open(FileName: documentPath, ReadOnly: readOnly, AddToRecentFiles: false, Visible: visible);
            }
            catch (COMException) when (!readOnly)
            {
                return documents.Open(documentPath);
            }
            catch (COMException) when (readOnly)
            {
                return documents.Open(documentPath, false, true);
            }
        }
        finally
        {
            ReleaseComObject(documents);
        }
    }

    private static void UpdateFields(dynamic document)
    {
        dynamic? docFields = null;
        try
        {
            docFields = document.Fields;
            docFields.Update();
        }
        finally
        {
            ReleaseComObject(docFields);
        }

        dynamic? sections = null;
        try
        {
            sections = document.Sections;
            foreach (dynamic section in sections)
            {
                try
                {
                    UpdateHeaderFooterCollectionFields(section.Headers);
                    UpdateHeaderFooterCollectionFields(section.Footers);
                }
                finally
                {
                    ReleaseComObject(section);
                }
            }
        }
        finally
        {
            ReleaseComObject(sections);
        }
    }

    private static void UpdateHeaderFooterCollectionFields(dynamic collection)
    {
        try
        {
            foreach (dynamic item in collection)
            {
                dynamic? range = null;
                dynamic? fields = null;
                try
                {
                    range = item.Range;
                    fields = range.Fields;
                    fields.Update();
                }
                finally
                {
                    ReleaseComObject(fields);
                    ReleaseComObject(range);
                    ReleaseComObject(item);
                }
            }
        }
        finally
        {
            ReleaseComObject(collection);
        }
    }

    private static void UpdateTablesOfContents(dynamic document)
    {
        dynamic? tocs = null;
        try
        {
            tocs = document.TablesOfContents;
            foreach (dynamic tableOfContents in tocs)
            {
                try
                {
                    tableOfContents.Update();
                    tableOfContents.UpdatePageNumbers();
                }
                finally
                {
                    ReleaseComObject(tableOfContents);
                }
            }
        }
        finally
        {
            ReleaseComObject(tocs);
        }
    }

    private static void Repaginate(dynamic document)
    {
        document.Repaginate();
    }

    private static HostLayoutMetrics ReadLayoutMetrics(dynamic document)
    {
        return new HostLayoutMetrics
        {
            PageCount = TryReadInt(() => document.ComputeStatistics(2)),
            ParagraphCount = TryReadCollectionCount(() => document.Paragraphs),
            TableCount = TryReadCollectionCount(() => document.Tables),
            FieldCount = TryReadCollectionCount(() => document.Fields),
            TableOfContentsCount = TryReadCollectionCount(() => document.TablesOfContents)
        };
    }

    private static int? TryReadCollectionCount(Func<dynamic> collectionAccessor)
    {
        dynamic? collection = null;
        try
        {
            collection = collectionAccessor();
            return Convert.ToInt32(collection.Count);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or FormatException or OverflowException or RuntimeBinderException)
        {
            return null;
        }
        finally
        {
            ReleaseComObject(collection);
        }
    }

    private static HostApplicationReport NewReport(string action, string documentPath, ResolvedHost host, bool executed) => new()
    {
        Action = action,
        RequestedHost = host.RequestedHost,
        ProgId = host.ProgId,
        Document = documentPath,
        Executed = executed
    };

    private static HostApplicationStep Step(string id, string status, string message) => new()
    {
        Id = id,
        Status = status,
        Message = message
    };

    private static void TrySet(dynamic target, string property, object value)
    {
        try
        {
            target.GetType().InvokeMember(property, System.Reflection.BindingFlags.SetProperty, null, target, new[] { value });
        }
        catch (COMException) { }
        catch (MissingMethodException) { }
        catch (RuntimeBinderException) { }
    }

    private static int? TryReadInt(Func<dynamic> read)
    {
        try
        {
            var value = read();
            return Convert.ToInt32(value);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or FormatException or OverflowException or RuntimeBinderException)
        {
            return null;
        }
    }

    private static void AddCloseDocumentStep(HostApplicationReport report, dynamic? document, bool saveChanges, bool keepOpen)
    {
        if (document is null)
        {
            report.Steps.Add(Step("closeDocument", "skipped", "No COM document was opened."));
            return;
        }

        if (keepOpen)
        {
            report.Steps.Add(Step("closeDocument", "skipped", "Document was left open because keepOpen was enabled."));
            return;
        }

        try
        {
            document.Close(SaveChanges: saveChanges);
            report.Steps.Add(Step("closeDocument", "applied", "The COM document was closed."));
        }
        catch (Exception ex) when (ex is COMException or RuntimeBinderException)
        {
            report.Steps.Add(Step("closeDocument", "warning", $"The COM document could not be closed: {ex.Message}"));
        }
    }

    private static void AddQuitApplicationStep(HostApplicationReport report, dynamic? application)
    {
        if (application is null)
        {
            report.Steps.Add(Step("quitApplication", "skipped", "No COM application was created."));
            return;
        }

        try
        {
            application.Quit();
            report.Steps.Add(Step("quitApplication", "applied", "The COM application was asked to quit."));
        }
        catch (Exception ex) when (ex is COMException or RuntimeBinderException)
        {
            report.Steps.Add(Step("quitApplication", "warning", $"The COM application could not be quit: {ex.Message}"));
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (!OperatingSystem.IsWindows() || value is null)
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(value))
            {
                Marshal.FinalReleaseComObject(value);
            }
        }
        catch (ArgumentException) { }
    }

    private sealed record ResolvedHost(string RequestedHost, string ProgId, Type ApplicationType);
}
