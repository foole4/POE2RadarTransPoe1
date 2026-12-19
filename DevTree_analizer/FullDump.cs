using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ExileCore.PoEMemory;

namespace DevTree;

public partial class DevPlugin
{
    // Capture plain values on the plugin thread. Edges are numeric IDs, not nested objects.
    private object CaptureRoots()
    {
        var ids=new Dictionary<object,int>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        var pending=new Queue<(object Value,int Depth)>();
        var roots=new List<object>();
        var rows=new List<object>();
        var errors=new List<string>();
        bool truncated=false;
        bool hidden=Settings.HideAddresses;
        int skipped=0, failed=0, budget=150000;
        object Link(object value,int depth)
        {
            if(value==null) return null;
            var type=value.GetType();
            if(value is string text) return text.Length<=2048?text:text.Substring(0,2048);
            if(value is IntPtr or UIntPtr) return hidden?null:value.ToString();
            if(type.IsPrimitive || type.IsEnum || value is decimal or DateTime or Guid)
                return Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture);
            if(value is Delegate or Type or MemberInfo || type.IsPointer) {skipped++;return null;}
            if(ids.TryGetValue(value,out int id)) return new {reference=id};
            if(depth>8 || ids.Count>=16000) { truncated=true; return null; }
            ids[value]=id=ids.Count+1;
            pending.Enqueue((value,depth));
            return new {reference=id};
        }
        foreach(var pair in _debugObjects.ToArray())
            roots.Add(new { name=pair.Key.Split(" (",StringSplitOptions.None)[0], value=Link(pair.Value,0) });
        void Error(string name,Exception error)
        {
            failed++;
            if(errors.Count<100) errors.Add(name+" "+error.GetBaseException().GetType().Name);
        }
        while(pending.TryDequeue(out var item))
        {
            if(budget<=0) {truncated=true;break;}
            var obj=item.Value;
            var type=obj.GetType();
            var fields=new Dictionary<string,object>();
            rows.Add(new { id=ids[obj], type=type.FullName,fields });
            if(obj is IEnumerable list)
            {
                try
                {
                    int index=0;
                    foreach(var child in list)
                    {
                        if(--budget<0 || index>=1024){truncated=true;break;}
                        fields[(index++).ToString()]=Link(child,item.Depth+1);
                    }
                }
                catch(Exception e){Error(type.Name,e);}
                continue;
            }
            if(type.Namespace?.StartsWith("System",StringComparison.Ordinal)==true && !type.IsValueType)
            {skipped++;continue;}
            foreach(var member in type.GetMembers(BindingFlags.Public|BindingFlags.Instance))
            {
                if(member is not (PropertyInfo or FieldInfo)) continue;
                if(--budget<0){truncated=true;break;}
                string name=member.Name;
                if((hidden && (name.Contains("Address") || name.Contains("Pointer") || name.EndsWith("Ptr"))) ||
                    name is "M" or "Memory" or "Process" || new[]{"Password","Token","Secret","Cookie","Credential"}.Any(x=>name.Contains(x,StringComparison.OrdinalIgnoreCase)))
                {skipped++;continue;}
                try
                {
                    if(member is PropertyInfo p && p.GetMethod!=null && p.GetIndexParameters().Length==0)
                        fields[name]=Link(p.GetValue(obj),item.Depth+1);
                    else if(member is FieldInfo f) fields[name]=Link(f.GetValue(obj),item.Depth+1);
                }
                catch(Exception e){Error(type.Name+"."+name,e);}
            }
        }
        return new { roots,rows,truncated,failed,skipped,errors };
    }
}
