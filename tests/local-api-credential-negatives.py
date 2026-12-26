"""Private real HTTP authentication negatives; no production or secret output."""
from __future__ import annotations
import hashlib
from http.client import HTTPConnection
import importlib.util
import json
import secrets
import sqlite3
import sys
import time
from contextlib import closing
from pathlib import Path

spec = importlib.util.spec_from_file_location('credential_negative_http', Path(__file__).with_name('local-api-credential-http.py'))
http = importlib.util.module_from_spec(spec)
spec.loader.exec_module(http)
need = http.need


def negatives(host, created):
    identity = created['id']
    key = bytes.fromhex(created['token'].split('.')[1])
    path = http.PREFIX + '/health?expectedActorUserId=' + created['actorUserId']

    def headers(method='GET', target=path, raw=b'', stamp=None, nonce=None):
        stamp = str(time.time_ns() // 1000000) if stamp is None else stamp
        nonce = secrets.token_hex(16) if nonce is None else nonce
        return [('X-DVR-API-Credential', identity), ('X-DVR-API-Time', stamp),
                ('X-DVR-API-Nonce', nonce), ('X-DVR-API-Signature', http.framed_mac(key,
                ['dvr-api-credential-v1','request',identity,method,target,stamp,nonce,hashlib.sha256(raw).hexdigest()]))]

    def send(h, method='GET', target=path, raw=b'', chunked=False):
        conn = HTTPConnection('127.0.0.1', http.urlsplit(host.origin).port, timeout=15)
        try:
            conn.putrequest(method, target)
            for k,v in h: conn.putheader(k,v)
            conn.putheader('Transfer-Encoding' if chunked else 'Content-Length', 'chunked' if chunked else str(len(raw)))
            conn.endheaders()
            if chunked:
                conn.send(('%x\r\n' % len(raw)).encode() + raw + b'\r\n0\r\n\r\n')
            elif raw: conn.send(raw)
            response = conn.getresponse()
            body = response.read(262145)
            need(len(body)<=262144,'negative-response-unbounded')
            return response.status, dict((k.lower(),v) for k,v in response.getheaders()), body
        finally: conn.close()

    def signed_refusal(answer, h, code):
        status, reply, raw = answer
        fields=dict(h)
        proof=http.framed_mac(key,['dvr-api-credential-v1','response',identity,fields['X-DVR-API-Time'],fields['X-DVR-API-Nonce'],str(status),hashlib.sha256(raw).hexdigest()])
        need(http.hmac.compare_digest(reply.get('x-dvr-api-response-signature',''),proof),'negative-response-proof-invalid')
        need(http.object_body(raw)=={'code':code},'negative-refusal-code-invalid')

    for name, change in [
        ('mixed',lambda h:h+[('X-DVR-MCP-Time','1')]),
        ('duplicate',lambda h:h+[h[0]]),
        ('authorization',lambda h:h+[('Authorization','Bearer synthetic')]),
        ('session-cookie',lambda h:h+[('Cookie','dvr_session=')]),
        ('duplicate-cookie',lambda h:h+[('Cookie','dvr_session=one'),('Cookie','dvr_session=two')]),
        ('bad-mac',lambda h:h[:-1]+[(h[-1][0],'0'*64)]),
    ]:
        need(send(change(headers()))[0]==401,'negative-'+name+'-admitted')
    need(send(headers(stamp=str(time.time_ns()//1000000-60000)))[0]==401,'negative-stale-admitted')
    h=headers()
    need(send(h)[0]==200,'negative-replay-positive-failed')
    need(send(h)[0]==401,'negative-replay-admitted')
    need(send(headers(),target=path+'&limit=1')[0]==401,'negative-altered-target-admitted')
    http.check(True,'api-credential-mixed-mac-replay-target-negatives')

    # Valid global Origin/CSRF with no browser session reaches the machine gate.
    raw=b'{}'; target=http.PREFIX+'/jobs/synthetic/cancel'
    h=headers('POST',target,raw)
    csrf=secrets.token_hex(32)
    h += [('Origin',host.origin),('Cookie','dvr_csrf='+csrf),('X-DVR-CSRF',csrf),('Content-Type','application/json')]
    def snapshot():
        with closing(sqlite3.connect(host.db,timeout=5)) as db:
            return {table:db.execute('SELECT * FROM '+table+' ORDER BY rowid').fetchall() for table in ('jobs','recordings','settings','sources')}
    before=snapshot()
    answer=send(h,'POST',target,raw)
    need(answer[0]==405,'negative-valid-csrf-post-not-machine-refused')
    signed_refusal(answer,h,'machine-method-not-allowed')
    need(snapshot()==before,'negative-api-post-mutated-rows')
    http.check(True,'api-credential-signed-post-valid-csrf-unchanged')

    # Streamed bound, not merely Content-Length rejection.
    raw=b'x'*4097
    need(send(headers('POST',target,raw)+[('Origin',host.origin),('Cookie','dvr_csrf='+csrf),('X-DVR-CSRF',csrf)],'POST',target,raw,True)[0]==401,'negative-chunked-bound-admitted')
    http.check(True,'api-credential-chunked-body-bound')
    conn=HTTPConnection('127.0.0.1',http.urlsplit(host.origin).port,timeout=12)
    try:
        conn.putrequest('POST',target)
        for k,v in headers('POST',target,b'x'*4096)+[('Origin',host.origin),('Cookie','dvr_csrf='+csrf),('X-DVR-CSRF',csrf)]:conn.putheader(k,v)
        conn.putheader('Content-Length','4096');conn.endheaders();conn.send(b'x')
        started=time.monotonic();response=conn.getresponse();body=response.read(262145)
        need(response.status==401 and len(body)<=262144 and time.monotonic()-started<10,'negative-slow-body-not-bounded')
    finally:conn.close()
    http.check(True,'api-credential-slow-body-deadline')

    # Compare two real independently nonced replies: substituting the first reply
    # into the second transport must fail response authentication before parsing.
    sys.path.insert(0,str(http.core.REPO/'tools/dvr-mcp'))
    try:
        import api_credential
        root=host.root/'negative-desktop'
        api_credential.import_token(str(root),created['token'])
        client=api_credential.ApiCredentialClient(host.origin,str(root),'full')
        original=client._send; saved=[]
        def capture(*args,**kwargs):
            reply=original(*args,**kwargs); saved.append(reply); return reply
        client._send=capture
        client.call('health',{'expected_actor_user_id':created['actorUserId']})
        def swapped(*args,**kwargs):
            original(*args,**kwargs)
            return saved[0]
        client._send=swapped
        try: client.call('health',{'expected_actor_user_id':created['actorUserId']})
        except api_credential.SafeError as error:
            need(error.code=='response-authentication-failed','negative-swapped-proof-code')
        else: raise AssertionError('negative-swapped-proof-admitted')
    finally: sys.path.pop(0)
    http.check(True,'api-credential-swapped-real-response-refused')

    # Synchronize an already admitted 200 response with durable revoke. This
    # holds client delivery, not a backend DB read or an authorization lock.
    import threading
    status,race=host.browser.json('POST','/api/v1/api-credentials',{'name':'read revoke race'})
    need(status==201,'race-issuance-failed')
    race_key=bytes.fromhex(race['token'].split('.')[1]); race_id=race['id']
    admitted=threading.Event(); release=threading.Event(); outcome=[]
    stamp=str(time.time_ns()//1000000); nonce=secrets.token_hex(16)
    race_headers={'X-DVR-API-Credential':race_id,'X-DVR-API-Time':stamp,'X-DVR-API-Nonce':nonce,
      'X-DVR-API-Signature':http.framed_mac(race_key,['dvr-api-credential-v1','request',race_id,'GET',path,stamp,nonce,hashlib.sha256(b'').hexdigest()])}
    def held_read():
        conn=HTTPConnection('127.0.0.1',http.urlsplit(host.origin).port,timeout=15)
        try:
            conn.request('GET',path,headers=race_headers); response=conn.getresponse()
            if response.status!=200: return
            admitted.set()
            if not release.wait(15): return
            raw=response.read(262145)
            proof=http.framed_mac(race_key,['dvr-api-credential-v1','response',race_id,stamp,nonce,'200',hashlib.sha256(raw).hexdigest()])
            outcome.append(len(raw)<=262144 and http.hmac.compare_digest(response.getheader('X-DVR-API-Response-Signature',''),proof))
        except Exception: pass
        finally:conn.close()
    worker=threading.Thread(target=held_read,daemon=True);worker.start()
    try:
        need(admitted.wait(15),'race-read-not-admitted')
        need(host.browser.json('POST','/api/v1/api-credentials/'+race_id+'/revoke',{})[0]==204,'race-revoke-failed')
        status,body=http.signed_get(http.PublicProxy(host.origin),race_id,race_key,path)
        need(status==403 and body=={'code':'api-credential-revoked'},'race-subsequent-read-admitted')
    finally:
        release.set();worker.join(20)
    need(not worker.is_alive() and outcome==[True],'race-admitted-delivery-not-finished')
    http.check(True,'api-credential-revoke-subsequent-refusal-held-delivery')

original=http.exercise

def exercise(host):
    def checked(host, created):
        try:
            return negatives(host, created)
        except AssertionError:
            raise
        except Exception as error:
            import traceback
            frame = traceback.extract_tb(error.__traceback__)[-1]
            raise AssertionError('negative-exception-' + type(error).__name__.lower() + '-' + str(frame.lineno)) from None
    return original(host,desktop_callback=checked)
http.exercise=exercise
if __name__=='__main__': raise SystemExit(http.main())
