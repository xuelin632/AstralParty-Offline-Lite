using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace MapExtractor;

public sealed class MapNodeJson
{
    public int Id { get; set; }
    public int LandType { get; set; }
    public int InitDirLandId { get; set; }
    public int PlayerSerialNumber { get; set; }
    public int JumpNodeId { get; set; }
    public List<int> NeighborLandIds { get; set; } = new();
}

public sealed class MapTopologyJson
{
    public string AssetName { get; set; } = "";
    public List<MapNodeJson> Nodes { get; set; } = new();
}

internal static class Program
{
    private static readonly HashSet<string> Tables = new() { "ChoosingTimeLimit", "Character", "Skin", "Item", "Card", "Map", "Monster", "Event", "MapEvent", "Destiny", "Divination", "Land", "Mutator", "Round", "Relic", "Fashion", "Skill", "Buff", "Upgrade", "Bot", "GameMode", "Global", "PVEMission", "PVENurturance", "Summon", "STRPVEMission", "STRPVENurturance", "STRCharacter", "STRSkin", "STRMap", "STRCard", "STRSkill", "STRBuff", "STRRelic", "STRMonster", "STREvent", "STRMapEvent", "STRDestiny", "STRMutator", "STRSummon" };
    private static readonly HashSet<string> Assemblies = new() { "AstralParty.Runtime.dll", "Cinemachine.dll", "DOTween.dll", "EasySave3.Runtime.dll", "Google.Protobuf.Runtime.dll", "mscorlib.dll", "spine-csharp.dll", "spine-unity.dll", "System.Core.dll", "System.dll", "UniTask.Addressables.dll", "UniTask.dll", "Unity.Addressables.dll", "Unity.RenderPipelines.Core.Runtime.dll", "Unity.ResourceManager.dll", "UnityEngine.AssetBundleModule.dll", "UnityEngine.CoreModule.dll", "UnityEngine.JSONSerializeModule.dll" };
    private static readonly Dictionary<string,string> Files = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string Version = "catalog_3.3.0";
    private static readonly string Data = "AstralParty_CN_Data";
    private static readonly string Cache = "com.unity.addressables";
    private static readonly string Assets = @"StreamingAssets\aa\StandaloneWindows64";
    private static readonly List<(string Source,string Target)> Links = new();

    private static bool ValidId(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-fA-F0-9]{32}$");
    private static string Sha(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    private static void IndexCache(string source, string target, HashSet<string> needed, bool fallback)
    {
        if (!Directory.Exists(source)) return;
        int before = Links.Count;
        foreach (string dir in Directory.EnumerateDirectories(source))
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(dir), "^[A-Fa-f0-9]{32}(_[a-zA-Z0-9_]+)?$")) continue;
            foreach (string item in Directory.EnumerateDirectories(dir))
            {
                var id = Path.GetFileName(item);
                if (!needed.Contains(id) || (fallback && Files.ContainsKey(id))) continue;
                string file = Path.Combine(item, "__data");
                if (!File.Exists(file) || new FileInfo(file).Length == 0 || !File.Exists(Path.Combine(item, "__info"))) continue;
                Files[id] = file;
                Links.Add((file,Path.Combine(target, Path.GetFileName(dir),id,"__data")));
            }
        }
        Console.WriteLine($"{(fallback ? "Backup" : "Cache")} packages: {Links.Count-before}");
    }

    // The compact Unity catalog stores each key's resource entry indices in a
    // bucket. Each entry has seven Int32 fields; field 2 points to the dependency bucket.
    private static Dictionary<string, List<string>> BundleIndex(string catalogFile)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(catalogFile));
        var root = json.RootElement;
        var ids = root.GetProperty("m_InternalIds");
        var keys = root.GetProperty("m_KeyDataString").GetBytesFromBase64();
        var entries = root.GetProperty("m_EntryDataString").GetBytesFromBase64();
        var buckets = root.GetProperty("m_BucketDataString").GetBytesFromBase64();
        int number = BitConverter.ToInt32(buckets,0);
        int entryCount = BitConverter.ToInt32(entries,0);
        if (number <= 0 || number > buckets.Length/8 || entryCount <= 0 || entries.Length != 4L + 28L*entryCount)
            throw new InvalidDataException("Unsupported Addressables catalog layout.");
        var offsets = new int[number];
        int pos = 4;
        for (int i=0; i<number; i++)
        {
            offsets[i]=pos;
            int n=BitConverter.ToInt32(buckets,pos+4);
            if(n<0 || n>entryCount) throw new InvalidDataException("Invalid catalog bucket");
            pos=checked(pos+8+4*n);
        }
        if(pos!=buckets.Length) throw new InvalidDataException("Incomplete catalog buckets");
        IEnumerable<int> Rows(int bucket)
        {
            int offset = offsets[bucket];
            int count = BitConverter.ToInt32(buckets,offset+4);
            for(int i=0; i<count; i++)
            {
                int index = BitConverter.ToInt32(buckets,offset+8+4*i);
                if(index<0 || index>=entryCount)throw new InvalidDataException("Invalid catalog index");
                yield return 4+index*28;
            }
        }
        var found = new Dictionary<string,List<string>>();
        for(int i=0;i<number;i++)
        {
            int p=BitConverter.ToInt32(buckets,offsets[i]);
            if(keys[p]!=0)continue;
            int size=BitConverter.ToInt32(keys,p+1);
            if(size<1 || size>64)continue;
            string name=System.Text.Encoding.ASCII.GetString(keys,p+5,size);
            if(name is not ("GameData_CN" or "AstralParty.Runtime.dll" or "UnityEngine.CoreModule.dll") &&
                !System.Text.RegularExpressions.Regex.IsMatch(name,@"^Map_[0-9]+$"))continue;
            var paths=new List<string>();
            foreach(int dep in Rows(i).Select(row=>BitConverter.ToInt32(entries,row+8)).Distinct())
            {
                if(dep<0)continue;
                foreach(int row in Rows(dep))
                {
                    var path=ids[BitConverter.ToInt32(entries,row)].GetString();
                    if(Files.TryGetValue(Path.GetFileNameWithoutExtension(path),out var file) && !paths.Contains(file))
                        paths.Add(file);
                }
            }
            found[name]=paths;
        }
        return found;
    }

    private static void ReadTables(AssetsManager am, string file, string root)
    {
        var bundle = am.LoadBundleFile(file,unpackIfPacked:true);
        try
        {
            var entries = bundle.file.BlockAndDirInfo.DirectoryInfos;
            for (int i=0;i<entries.Count;i++)
            {
                if ((entries[i].Flags & 4)==0) continue;
                var asset = am.LoadAssetsFileFromBundle(bundle,i).file;
                foreach (var info in asset.GetAssetsOfType(AssetClassID.TextAsset))
                {
                    var reader=asset.Reader;
                    reader.Position = info.GetAbsoluteByteOffset(asset);
                    var key=reader.ReadCountStringInt32();
                    string output;
                    if (Assemblies.Contains(key)) output=Path.Combine(root,"src","Protocol",key);
                    else if (key == "Chat" || Tables.Contains(key)) output=Path.Combine(root,"ServerData","configs",key+".bin");
                    else continue;
                    reader.Align();
                    int len=reader.ReadInt32();
                    if (len<0 || len>50_000_000) throw new InvalidDataException(key);
                    var bytes=reader.ReadBytes(len);
                    if (bytes.Length != len) throw new InvalidDataException(key);
                    File.WriteAllBytes(output,bytes);
                }
            }
        }
        finally { am.UnloadAll(); }
    }

    private static void Extract(string catalogFile,string root)
    {
        var catalog=BundleIndex(catalogFile);
        var am=new AssetsManager();
        var bundles=new HashSet<string>();
        foreach(var key in new[]{"GameData_CN","AstralParty.Runtime.dll","UnityEngine.CoreModule.dll"})
        {
            if(!catalog.TryGetValue(key,out var locations)) throw new InvalidDataException("Missing catalog entry: "+key);
            bundles.UnionWith(locations);
        }
        foreach(var dir in new[]{@"src\Protocol",@"ServerData\configs",@"ServerData\maps"})
            Directory.CreateDirectory(Path.Combine(root,dir));
        foreach(string file in bundles) ReadTables(am,file,root);
        foreach(string name in Assemblies)
            if(!File.Exists(Path.Combine(root,@"src\Protocol",name))) throw new InvalidDataException("Missing dependency: "+name);
        foreach(string name in Tables)
            if(!File.Exists(Path.Combine(root,@"ServerData\configs",name+".bin"))) throw new InvalidDataException("Missing table: "+name);
        int count=0;
        foreach(var entry in catalog)
        {
            var key=entry.Key?.ToString() ?? "";
            if(!System.Text.RegularExpressions.Regex.IsMatch(key,@"^Map_[0-9]+$"))continue;
            foreach(string path in entry.Value)
            {
                try
                {
                    var nodes=ExtractMapUnitLands(am,path,key);
                    if(nodes.Count==0)continue;
                    var topology=new MapTopologyJson{AssetName=key,Nodes=nodes};
                    File.WriteAllText(Path.Combine(root,@"ServerData\maps",key+".json"),JsonSerializer.Serialize(topology));
                    count++;
                    break;
                }
                finally {am.UnloadAll();}
            }
        }
        Console.WriteLine($"Local inputs: {count} maps, {Tables.Count} tables, {Assemblies.Count} managed libraries.");
        if (count==0) throw new InvalidDataException("No playable maps found.");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint="CreateHardLinkW", CharSet=System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling=true,SetLastError=true)]
    private static extern bool CreateLink(string destination,string source,IntPtr reserved);

    private static void LinkAll(string root)
    {
        foreach (var (source,target) in Links)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            if(Path.GetFileName(source)=="__data")
                File.Copy(Path.Combine(Path.GetDirectoryName(source),"__info"),Path.Combine(Path.GetDirectoryName(target),"__info"));
            if (!CreateLink(target,source,IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(),"Cannot link. Place Lite on the same NTFS volume as the game. "+target);
        }
        File.WriteAllLines(Path.Combine(root,"shared-files.txt"),Links.Select(x=>x.Target));
    }

    public static int Main(string[] args)
    {
        try
        {
            var (game,profile,root,userDir,backup,mode)=(args[0],args[1],args[2],args[3],args[4],args[5]);
            var gameData=Path.Combine(game,Data);
            var clientData=Path.Combine(root,"Client",Data);
            var catalog=Path.Combine(profile,Cache,Version+".json");
            var catalogHash=Sha(catalog);
            var needed=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var builtIn=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using(var json=JsonDocument.Parse(File.ReadAllBytes(catalog)))
            foreach(var item in json.RootElement.GetProperty("m_InternalIds").EnumerateArray())
            {
                string id=item.GetString() ?? "";
                if(!id.EndsWith(".bundle",StringComparison.OrdinalIgnoreCase))continue;
                var key=Path.GetFileNameWithoutExtension(id);
                if(!ValidId(key))throw new InvalidDataException("Unsupported bundle name");
                if(id.StartsWith("{App.WebServerConfig.Path}"))needed.Add(key);
                else if(id.StartsWith("{UnityEngine.AddressableAssets.Addressables.RuntimePath}"))builtIn.Add(key);
                else throw new InvalidDataException("Unsupported catalog location");
            }
            if(builtIn.Count==0 || needed.Count==0)throw new InvalidDataException("Incomplete catalog");
            foreach(var file in Directory.EnumerateFiles(Path.Combine(gameData,Assets),"*.bundle"))
            {
                var id=Path.GetFileNameWithoutExtension(file);
                if(!ValidId(id) || new FileInfo(file).Length==0)continue;
                Files[id]=file;
                Links.Add((file,Path.Combine(clientData,Assets,Path.GetFileName(file))));
            }
            var missing=builtIn.Except(Files.Keys).ToList();
            foreach (var id in needed) Files.Remove(id);
            Console.WriteLine($"Steam bundles: {Links.Count}. Required cache IDs: {needed.Count}.");
            string rel=Path.Combine(Cache,"AssetBundles");
            IndexCache(Path.Combine(profile,rel),Path.Combine(userDir,rel),needed,false);
            IndexCache(Path.Combine(gameData,rel),Path.Combine(clientData,rel),needed,false);
            if(backup!="-")IndexCache(backup,Path.Combine(clientData,rel),needed,true);
            missing.AddRange(needed.Except(Files.Keys));
            if (missing.Count>0)throw new InvalidDataException($"Missing {missing.Count} bundles. Check Steam and cache versions. First IDs: "+string.Join(", ",missing.Take(6)));
            Console.WriteLine($"Shared resource data: {Links.Sum(x=>new FileInfo(x.Source).Length)/1048576} MiB");
            var snapshot=Directory.CreateDirectory(Path.Combine(root,@"LocalCatalog\Snapshot")).FullName;
            var pins=new List<string>();
            foreach(var suffix in new[]{".hash",".json"})
            {
                var name=Version+suffix;
                var local=Path.Combine(snapshot,name);
                File.Copy(Path.Combine(profile,Cache,name),local);
                pins.Add(Sha(local));
            }
            if (pins[1]!=catalogHash) throw new InvalidDataException("Catalog changed during setup.");
            File.WriteAllLines(Path.Combine(snapshot,"local.sha256"),pins);
            Extract(Path.Combine(snapshot,Version+".json"),root);
            if (mode=="install")
            {
                Directory.CreateDirectory(Path.Combine(userDir,Cache));
                foreach(var ext in new[]{".hash",".json"})
                    File.Copy(Path.Combine(snapshot,Version+ext),Path.Combine(userDir,Cache,Version+ext));
                LinkAll(root);
                File.WriteAllText(Path.Combine(userDir,".seeded"),"");
            }
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex.Message);return 1;}
    }


    private static List<MapNodeJson> ExtractMapUnitLands(AssetsManager am, string bundlePath, string mapName)
    {
        var result = new List<MapNodeJson>();
        var bun = am.LoadBundleFile(bundlePath, unpackIfPacked: true);
        for (int i = 0; i < bun.file.BlockAndDirInfo.DirectoryInfos.Count; i++)
        {
            var dir = bun.file.BlockAndDirInfo.DirectoryInfos[i];
            if ((dir.Flags & 4) == 0) continue;
            var afileInst = am.LoadAssetsFileFromBundle(bun, i);
            var afile = afileInst.file;

            foreach (var mbInfo in afile.GetAssetsOfType(AssetClassID.MonoBehaviour))
            {
                var typeTreeType = afile.Metadata.FindTypeTreeTypeByScriptIndex(mbInfo.GetScriptIndex(afile));
                bool hasNodeInfo = typeTreeType != null &&
                                   typeTreeType.Nodes.Any(n => n.GetNameString(typeTreeType.StringBufferBytes) == "nodeInfo");
                if (!hasNodeInfo) continue;

                var baseField = am.GetBaseField(afileInst, mbInfo);
                if (baseField == null) continue;
                var ni = baseField["nodeInfo"];
                if (ni == null || ni.IsDummy) continue;

                var node = new MapNodeJson
                {
                    Id = ni["_id"].AsInt,
                    LandType = ni["_landType"].AsInt,
                    InitDirLandId = ni["_initDirLandId"].AsInt,
                    PlayerSerialNumber = ni["_playerSerialNumber"].AsInt,
                    JumpNodeId = ni["_JumpNodeId"].AsInt,
                };
                var neighArr = ni["_neighborLandIds"]["Array"];
                if (neighArr != null && !neighArr.IsDummy)
                {
                    foreach (var child in neighArr.Children)
                    {
                        node.NeighborLandIds.Add(child.AsInt);
                    }
                }
                if (node.Id >= 0)
                {
                    result.Add(node);
                }
            }
        }
        return result;
    }
}
