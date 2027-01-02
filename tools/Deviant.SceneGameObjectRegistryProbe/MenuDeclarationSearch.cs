using System.Text.Json;
using Deviant.Archives;
using Deviant.Browser;

internal static class MenuDeclarationSearch
{
    internal static async Task RunAsync(string path,string[] terms,bool exactCatalogIds=false)
    {
        if(terms.Length is <1 or >8)throw new ArgumentException("Supply 1–8 terms.");
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token=timeout.Token;
        var snapshot=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        var budget=new AssetMemoryBudget(384L<<20);
        using(var index=await SceneGameObjectRegistryIndex.ReadAsync(snapshot,budget,token))
        {
            foreach(var term in terms)
            {
                var page=exactCatalogIds?
                    index.SearchCatalogDeclarations(uint.Parse(term,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture),256,true,token):
                    index.SearchDeclarations(term,256,true,token);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    Term=term,ExactCatalogIds=exactCatalogIds,index.QualifiedGroups,index.GroupCount,index.ObjectCount,index.SceneRootCount,
                    page.MatchCount,page.IncompleteScope,page.Truncated,
                    Matches=page.Matches.Select(m=>new
                    {
                        m.GroupName,m.Declaration.StoredLabel,m.Declaration.Guid,m.Declaration.GroupIdentity,
                        m.Declaration.ParentGuid,CatalogId=m.Declaration.Catalog?.CatalogId,
                        CharacterCatalogId=m.Declaration.CharacterCatalog?.CatalogId,
                        ChildPath=m.Declaration.ChildPath?.StoredPath,
                        Scene=m.Declaration.Catalog is { } catalog?index.GetQualifiedSceneCatalog(catalog.CatalogId)?.Scene:null
                    })
                }));
            }
            index.EnsureCurrent(snapshot);
        }
        if(budget.UsedBytes!=0)throw new InvalidOperationException("Registry budget leaked.");
    }
}