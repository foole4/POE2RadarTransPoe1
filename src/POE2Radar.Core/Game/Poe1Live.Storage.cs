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
            bool side=prefix=="2/0/0/1/4/2/";
            var matches=nodes.Where(n=>n.Path.StartsWith(prefix,StringComparison.Ordinal) &&
                string.Equals(n.Text?.Trim(),name,StringComparison.OrdinalIgnoreCase))
                .GroupBy(n=>n.Path[prefix.Length..].Split('/')[0]).ToArray();
            string list=side?"Правый список":"Вкладки папки";
            if(matches.Length!=1 || !int.TryParse(matches[0].Key,out int index))
                return new(false,null,$"{list} · {name} · совпадений {matches.Length}. Проверьте видимость списка");
            var button=nodes.FirstOrDefault(n=>n.Path==prefix+index && n.IsVisible==true);
            var label=matches[0].FirstOrDefault(n=>n.IsVisible==true && n.Width>0 && n.Height>0);
            var click=label??button;
            // The selected folder tab moves to the end of the UI children.
            // Pages retain their left-to-right order. Skip the decorative strip.
            if(!side)
            {
                var row=nodes.Where(n=>n.Path.StartsWith(prefix,StringComparison.Ordinal) &&
                    int.TryParse(n.Path[prefix.Length..],out _) && n.Width>0 && n.Height>0 &&
                    nodes.Any(child=>child.Path.StartsWith(n.Path+"/",StringComparison.Ordinal)))
                    .OrderBy(n=>n.X).ToArray();
                int visual=Array.FindIndex(row,n=>n.Path==prefix+index);
                if(visual<0 || row.Length!=pages.Length || row.Select(n=>n.X).Distinct().Count()!=row.Length ||
                   row.Any(n=>n.IsVisible!=true) || !pages.Any(n=>n.Path==pagePrefix+visual))
                    return new(false,null,$"{list} · {name} · неполный ряд кнопок {row.Length}/{pages.Length}");
                index=visual;
            }
            var open=pages.Where(n=>n.IsVisible==true).ToArray();
            if(open.Length!=1)
                return new(false,null,$"{list} · ожидание одной активной страницы, видно {open.Length}");
            if(open[0].Path!=pagePrefix+index)
            {
                if(click==null || click.Width<=0 || click.Height<=0 || click.X<0 || click.Y<0 ||
                    click.X+click.Width>snapshot.Width || click.Y+click.Height>snapshot.Height)
                    return new(false,null,$"{list} · откройте список и прокрутите до {name}");
                return new(false,click,$"{list} · выбор {name} · индекс цели {index} · активный индекс {open[0].Path[pagePrefix.Length..]}");
            }
            selected=open[0];
            return new(true,null,name);
        }
        var top=Resolve("2/0/0/1/4/2/",folder.Length>0?folder:tab,"2/0/0/1/1/",out var parent);
        if(!top.Ready || parent==null) return top;
        var nested=nodes.FirstOrDefault(n=>n.Kind=="page" && n.Path.StartsWith(parent.Path+"/",StringComparison.Ordinal));
        if(folder.Length==0) return nested==null?top:new(false,null,"Укажите папку");
        if(nested==null) return new(false,null,"Нет подвкладок");
        var root=string.Join("/",nested.Path.Split('/').Take(8));
        return Resolve(root+"/0/",tab,root+"/1/",out _);
    }
}
