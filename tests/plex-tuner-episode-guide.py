"""Check the loopback tuner's XMLTV against scheduled jobs from an isolated provider."""
import importlib.util
import secrets
import sqlite3
import sys
import tempfile
import threading
import uuid
import xml.etree.ElementTree as ET
from contextlib import closing
from http.server import ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlencode
from urllib.request import urlopen

def fixture(name):
    spec=importlib.util.spec_from_file_location(name,Path(__file__).with_name(name+".py"))
    module=importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module

live=fixture("core-flow-live")
find=fixture("core-find-http")
provider=find.Fixture()
shows=[("Anna's Inn",f"S01 E{n} {title}",None,None) for n,title in enumerate(
    ["The Lost Suitcase","No Boat, No Breakfast","Room Wars: Attic or Cellar","Family Cookin'"],86)]
shows += [("Feature film","S01 E90 Misleading prose","Movie",None),
          ("Town hall","An event with no episode number",None,None),
          ("Kids & More","Full description <with markup>","Series",("xmltv_ns","1.3.0/2")),
          ("Collision","S01 E90 Special A",None,("dd_progid","EP-SPECIAL-A")),
          ("Collision","S01 E90 Special B",None,("dd_progid","EP-SPECIAL-B")),
          ("Collision","S01 E90 Another listing",None,None),
          ("Structured","Guide text",None,("onscreen","S03E04")),
          ("Disagrees","S01 E94 Different number",None,("onscreen","S01E95"))]
expired=set()

def xml(_source):
    tv=ET.Element("tv")
    for i,(title,desc,category,key) in enumerate(shows):
        if i in expired:
            continue
        minutes=30*(i+1)
        p=ET.SubElement(tv,"programme",channel="garden",start=provider.stamp(minutes),stop=provider.stamp(minutes+10))
        ET.SubElement(p,"title").text=title
        if title=="Kids & More":
            ET.SubElement(p,"sub-title").text="Boats & Bridges"
        ET.SubElement(p,"desc").text=desc
        if category:
            ET.SubElement(p,"category").text=category
        if key:
            ET.SubElement(p,"episode-num",system=key[0]).text=key[1]
    return ET.tostring(tv,encoding="utf-8")

provider.xml=xml
with tempfile.TemporaryDirectory(dir=live.SCRATCH,prefix="plex-series-guide-") as root, \
     ThreadingHTTPServer(("127.0.0.1",0),find.handler(provider)) as server:
    provider.base=f"http://127.0.0.1:{server.server_port}"
    thread=threading.Thread(target=server.serve_forever,daemon=True)
    thread.start()
    tuner=live.port()
    host=live.Host(Path(sys.argv[1]).resolve(),Path(root),dict(live.child_env(),Dvr__PlexTunerPort=str(tuner)))
    try:
        host.start()
        host.token=host.request("GET","/csrf")["csrfToken"]
        account={"username":"test","password":secrets.token_urlsafe(32)}
        host.request("POST","/setup",{**account,"bootstrapCapability":(host.state/"setup-capability.txt").read_text().strip()})
        host.request("POST","/session",account)
        source=host.request("POST","/sources",{"name":"Local fixture","playlistUrl":provider.base+"/one.m3u",
            "epgUrl":provider.base+"/one.xml","enabled":True})
        host.request("POST",f"/sources/{source['id']}/imports")
        host.request("PATCH","/settings",{"freeSpaceReserveBytes":1024**3,"quotaBytes":3*1024**3,
            "approveStorageRoot":True,"approveStoragePolicy":True,"expectedStorageRoot":str(host.media)})
        feed=host.rows("SELECT id FROM channels WHERE name='Garden Television'")[0]["id"]
        for row in host.rows("SELECT id FROM guide_airings WHERE current=1 ORDER BY start_ms"):
            selection={"airingId":row["id"],"feedId":feed,"prePaddingSeconds":0,"postPaddingSeconds":0,
                       "activateFeed":False,"acknowledgeUnverifiedCompatibility":True,"acknowledgeLateStart":False}
            review=host.request("GET","/recording-readiness?"+urlencode(selection))
            assert review["confirmationAllowed"], review
            host.request("POST","/recording-intents",{**selection,"clientIntentKey":str(uuid.uuid4()),
                "expectedSettingsVersion":review["settingsVersion"],"expectedCatalogueVersion":review["catalogueVersion"]})

        def guide():
            with urlopen(f"http://127.0.0.1:{tuner}/guide.xml",timeout=5) as response:
                return ET.parse(response).getroot()

        tv=guide()
        assert tv.find("channel").get("id")=="dvr.recording"
        programmes=tv.findall("programme")
        assert len(programmes)==len(shows) and all(p.get("channel")=="dvr.recording" for p in programmes)
        def episode(p):
            return p.findtext("episode-num[@system='xmltv_ns']")
        assert [episode(p) for p in programmes[:4]]==["0.85.","0.86.","0.87.","0.88."]
        assert all(p.findtext("category")=="Series" and p.find("sub-title") is None for p in programmes[:4])
        assert [p.findtext("desc") for p in programmes]==[show[1] for show in shows]
        assert [(x.findtext("category"),episode(x)) for x in programmes[4:6]]==[("Movie",None),(None,None)]
        assert programmes[6].findtext("sub-title")=="Boats & Bridges" and episode(programmes[6])=="1.3.0/2"
        assert all(episode(p) is None for p in programmes[7:10])
        assert episode(programmes[10])=="2.3." and episode(programmes[11]) is None
        # When a listing expires on refresh, the scheduled booking retains its original episode number.
        expired.add(0)
        host.request("POST",f"/sources/{source['id']}/imports")
        assert episode(guide().find("programme"))=="0.85."
        # Model a hold and a cancelled job on this disposable database.
        with closing(sqlite3.connect(host.db)) as db, db:
            booked=db.execute("SELECT id,recording_id FROM jobs ORDER BY start_ms").fetchall()
            db.execute("INSERT INTO recording_content_reviews(recording_id,reason) VALUES(?,'wrong-programme')",(booked[0][1],))
            db.execute("UPDATE jobs SET state='cancelled' WHERE id=?",(booked[1][0],))
        assert [episode(p) for p in guide().findall("programme") if p.findtext("title")=="Anna's Inn"]==["0.87.","0.88."]
        provider.xml=lambda _:ET.tostring(tv,encoding="utf-8")
        provider.playlist=lambda _:(f'#EXTM3U\n#EXTINF:-1 tvg-id="dvr.recording",DVR Recording\n'
                                    f'{provider.base}/stream/recording.ts\n').encode()
        receptor=host.request("POST","/sources",{"name":"XMLTV receiver","playlistUrl":provider.base+"/two.m3u",
                              "epgUrl":provider.base+"/two.xml","enabled":True})
        host.request("POST",f"/sources/{receptor['id']}/imports")
        ingested=host.rows("""SELECT a.season_number,a.episode_number FROM guide_airings a JOIN source_guides g ON g.id=a.guide_id
                           WHERE g.source_id=? AND a.current=1 AND a.title=? ORDER BY a.start_ms""",(receptor["id"],"Anna's Inn"))
        assert [(row["season_number"],row["episode_number"]) for row in ingested]==[(1,86),(1,87),(1,88),(1,89)]
        assert not any(path.startswith("/stream/") for path in provider.counts())
        print("Loopback XMLTV reimported four distinct episodes, preserved multipart and escaped metadata, "
              "omitted unsupported numbers, and retained movie and booking identities.")
    finally:
        live.stop(host.p)
        for log in host.logs:
            log.close()
        server.shutdown()
        thread.join(timeout=5)
