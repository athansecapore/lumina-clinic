"""Run against a freshly migrated, isolated demo DB and running local API."""
import datetime as dt, json, os, urllib.request, urllib.error, concurrent.futures
BASE=os.environ.get("API_URL","http://127.0.0.1:8080")
def call(method,path,body=None,token=None):
    headers={"Content-Type":"application/json"}
    if token: headers["Authorization"]="Bearer "+token
    request=urllib.request.Request(BASE+path, data=json.dumps(body).encode() if body is not None else None,headers=headers,method=method)
    try:
        with urllib.request.urlopen(request,timeout=10) as response:
            raw=response.read();return response.status,json.loads(raw) if raw else None
    except urllib.error.HTTPError as error:
        return error.code,None
def expect(code,result):
    assert result[0]==code,result
    return result[1]
expect(200,call("GET","/health"))
expect(401,call("GET","/api/admin/appointments"))
expect(401,call("POST","/api/auth/login",{"username":"admin","password":"wrong"}))
token=expect(200,call("POST","/api/auth/login",{"username":"admin","password":os.environ["DEMO_PASSWORD"]}))["accessToken"]
date=dt.datetime.now(dt.timezone(dt.timedelta(hours=8))).date()+dt.timedelta(days=2)
if date.weekday()==6: date+=dt.timedelta(days=1)
date=date.isoformat()
availability="/api/availability?treatmentId=s1&date="+date
assert "10:00" in expect(200,call("GET",availability))["times"]
booking={"treatmentId":"s1","date":date,"time":"10:00:00","alias":"Demo Test"}
with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
    results=list(pool.map(lambda _:call("POST","/api/appointments",booking),range(2)))
assert sorted(r[0] for r in results)==[200,409],results
appointment=next(r[1]["id"] for r in results if r[0]==200)
assert "10:00" not in expect(200,call("GET",availability))["times"]
expect(204,call("PATCH","/api/admin/appointments/"+appointment+"/schedule",{"date":date,"time":"12:00:00"},token))
times=expect(200,call("GET",availability))["times"]
assert "10:00" in times and "12:00" not in times,times
expect(204,call("PATCH","/api/admin/appointments/"+appointment,{"status":"Cancelled"},token))
assert "12:00" in expect(200,call("GET",availability))["times"]
print("PASS: auth, concurrency, availability, reschedule and cancellation")
