using System.Text.Encodings.Web;
using Microsoft.Net.Http.Headers;

namespace SharpPyxis.SqlServer.Facets.Mcp;

/// <summary>
/// What a link says when there is no file to give. Whoever reads it may be a colleague the link was
/// passed on to, who asked an agent for nothing: a sentence, in French or in English as their browser
/// prefers, and nothing of how the server works.
/// </summary>
internal static class ExportPage
{
    /// <summary>Whether French comes before English in what the browser accepts. English when it names neither.</summary>
    public static bool PrefersFrench(IEnumerable<StringWithQualityHeaderValue>? accepted) =>
        (accepted ?? [])
            .Where(language => language.Quality is not 0)
            .OrderByDescending(language => language.Quality ?? 1)
            .Select(language => language.Value.Value?.Split('-')[0].ToLowerInvariant())
            .FirstOrDefault(language => language is "fr" or "en") == "fr";

    /// <summary>The page for an export in this state; a null state is a link no export answers to.</summary>
    public static string Render(ExportState? state, string? fileName, ExportFailure? failure, bool french)
    {
        var (title, text) = french ? French(state, fileName, failure) : English(state, fileName, failure);
        var encode = HtmlEncoder.Default;

        return $$"""
            <!DOCTYPE html>
            <html lang="{{(french ? "fr" : "en")}}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{encode.Encode(title)}}</title>
            <style>
            :root { color-scheme: light dark; }
            body { font: 1.05rem/1.6 system-ui, sans-serif; max-width: 34rem; margin: 18vh auto 0; padding: 0 1.5rem; overflow-wrap: anywhere; }
            h1 { font-size: 1.4rem; line-height: 1.3; }
            </style>
            </head>
            <body>
            <h1>{{encode.Encode(title)}}</h1>
            <p>{{encode.Encode(text)}}</p>
            </body>
            </html>
            """;
    }

    private static (string Title, string Text) French(ExportState? state, string? fileName, ExportFailure? failure) => state switch
    {
        ExportState.Running => ("Le fichier est en préparation",
            $"Le téléchargement de « {fileName} » commencera dès qu'il sera prêt. Cette page peut rester ouverte."),
        ExportState.Empty => ("Aucun résultat", "La demande ne correspond à aucune donnée : il n'y a pas de fichier à télécharger."),
        ExportState.Expired => ("Le fichier n'est plus disponible", $"« {fileName} » n'est gardé que quelques jours. Il est à redemander."),
        ExportState.Interrupted => ("La préparation du fichier a été interrompue", $"« {fileName} » est à redemander."),
        ExportState.Failed when failure is ExportFailure.Timeout => ("Le fichier n'a pas pu être préparé",
            "La préparation a pris trop de temps. Demander moins de données à la fois, sur une période plus courte par exemple."),
        ExportState.Failed when failure is ExportFailure.Space => ("Le fichier n'a pas pu être préparé",
            "Il ne tient pas dans l'espace réservé aux téléchargements. Demander moins de données à la fois, ou réessayer dans quelques jours."),
        ExportState.Failed => ("Le fichier n'a pas pu être préparé",
            "Une erreur s'est produite. Redemander le fichier et, si l'erreur revient, prévenir l'administrateur."),
        _ => ("Lien inconnu", "Aucun fichier ne correspond à cette adresse. Vérifier que le lien est complet."),
    };

    private static (string Title, string Text) English(ExportState? state, string? fileName, ExportFailure? failure) => state switch
    {
        ExportState.Running => ("The file is being prepared", $"The download of “{fileName}” will start once it is ready. This page can stay open."),
        ExportState.Empty => ("No result", "The request matches no data: there is no file to download."),
        ExportState.Expired => ("The file is no longer available", $"“{fileName}” is kept for a few days only. Ask for it again."),
        ExportState.Interrupted => ("The file was interrupted while being prepared", $"Ask for “{fileName}” again."),
        ExportState.Failed when failure is ExportFailure.Timeout => ("The file could not be prepared",
            "It took too long. Ask for less data at a time, over a shorter period for example."),
        ExportState.Failed when failure is ExportFailure.Space => ("The file could not be prepared",
            "It does not fit in the space kept for downloads. Ask for less data at a time, or try again in a few days."),
        ExportState.Failed => ("The file could not be prepared", "An error occurred. Ask for the file again and, if the error comes back, tell the administrator."),
        _ => ("Unknown link", "No file answers to this address. Check that the link is complete."),
    };
}
