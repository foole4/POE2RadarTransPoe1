namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    public static bool Protected(PanelNode item,int[] locked)
    {
        if(item.Column is not int x || item.Row is not int y || item.Columns is not int w || item.Rows is not int h ||
            item.GridColumns!=12 || item.GridRows!=5 || x<0 || y<0 || w<1 || h<1 || x+w>12 || y+h>5) return true;
        return locked.Any(i=>i%12>=x && i%12<x+w && i/12>=y && i/12<y+h);
    }

    public sealed record StorageTarget(bool Ready,PanelNode? Button,string Reason);
    public static StorageTarget Storage(PanelSnapshot snapshot,string panel,string folder,string tab)
    {
        var nodes=snapshot.Nodes.Where(n=>n.Panel==panel).ToArray();
        StorageTarget Resolve(string prefix,string name,string pagePrefix,out PanelNode? selected)
        {
            selected=null;
            var pages=nodes.Where(n=>n.Kind=="page" && n.Path.StartsWith(pagePrefix,StringComparison.Ordinal)
                && int.TryParse(n.Path[pagePrefix.Length..],out _)).ToArray();
            var buttons=nodes.Where(n=>n.Path.StartsWith(prefix,StringComparison.Ordinal)
                && int.TryParse(n.Path[prefix.Length..],out _) && n.IsVisible==true)
                .OrderBy(n=>n.X).ToArray();
            var match=buttons.Where(b=>nodes.Any(n=>(n.Path==b.Path || n.Path.StartsWith(b.Path+"/",StringComparison.Ordinal))
                && n.IsVisible==true && string.Equals(n.Text?.Trim(),name,StringComparison.OrdinalIgnoreCase))).ToArray();
            if(match.Length!=1 || buttons.Length!=pages.Length)
                return new(false,null,"Неоднозначная вкладка или неполный ряд · "+name);
            int index=Array.IndexOf(buttons,match[0]);
            // Compare the ordered dropdown with the visual tab row if both exist.
            if(prefix=="2/0/0/1/0/")
            {
                string menu="2/0/0/1/4/2/"+index+"/";
                var labels=nodes.Where(n=>n.Path.StartsWith(menu,StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(n.Text)).ToArray();
                if(labels.Length>0 && !labels.Any(n=>string.Equals(n.Text?.Trim(),name,StringComparison.OrdinalIgnoreCase)))
                    return new(false,null,"Порядок вкладок не совпадает с меню");
            }
            var open=pages.Where(n=>n.IsVisible==true).ToArray();
            if(open.Length!=1) return new(false,null,"Нет единственной активной страницы");
            if(open[0].Path!=pagePrefix+index) return new(false,match[0],"Выбор · "+name);
            selected=open[0];
            return new(true,null,name);
        }
        var top=Resolve("2/0/0/1/0/",folder.Length>0?folder:tab,"2/0/0/1/1/",out var parent);
        if(!top.Ready || parent==null) return top;
        var nested=nodes.FirstOrDefault(n=>n.Kind=="page" && n.Path.StartsWith(parent.Path+"/",StringComparison.Ordinal));
        if(folder.Length==0) return nested==null?top:new(false,null,"Укажите папку");
        if(nested==null) return new(false,null,"Нет подвкладок");
        var root=string.Join("/",nested.Path.Split('/').Take(8));
        return Resolve(root+"/0/",tab,root+"/1/",out _);
    }
}
