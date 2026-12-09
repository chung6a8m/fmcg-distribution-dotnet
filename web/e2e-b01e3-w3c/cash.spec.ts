import { chromium, expect, test, type Page, type Request } from '@playwright/test'
import { captureTripUi, projectRead, tripSelector, type Endpoint } from './cash-witness'
import { readFileSync, renameSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'

const api = '/api/synthetic/app02d3'
type ReadWitness = { tab: string; endpoint: Endpoint; status: number | null;
  bodyState: 'pending' | 'captured' | 'invalid' | 'unavailable' | 'not_applicable';
  body: unknown; failure: string | null }
test('W3C ordinary cashier and independent case-work through persistent DEV', async () => {
  const { APP02C1_RUN_ID: runId, APP02C1_WEB_URL: baseURL, B01W3C_DIR: directory,
    B01W3C_PHASE: phase, B01W3C_TENANT: tenant, B01W3C_TRIP: trip, B01W3C_OFFER: offer,
    B01W3C_PROFILE: profile, B01W3C_CASHIER: cashier, B01W3C_ASSIGNEE: assignee,
    B01W3C_MAKER: maker, B01W3C_CHECKER: checker } = process.env
  if (!runId || !baseURL || !directory || !phase || !tenant || !trip || !offer ||
      !profile || !cashier || !assignee || !maker || !checker) throw new Error('W3C owned context missing')
  const file = join(directory, phase + '-' + tenant + '.json')
  const result: {runId:string;tenant:string;phase:string;trip:string;offer:string;caseId:string;
    requestJson:string;replayJson:string;outcome:unknown;replay:unknown;lookup:unknown;
    actions:unknown[];recount:unknown;posts:number;lookups:number;secondTab:boolean;status:string;
    reads:ReadWitness[]; dom:Record<string,unknown>[]} = {
    runId,tenant,phase,trip,offer,caseId:'',requestJson:'',replayJson:'',outcome:null,replay:null,lookup:null,
    actions:[],recount:null,posts:0,lookups:0,secondTab:false,status:'INCOMPLETE_OR_FAILED',reads:[],dom:[]
  }
  function save() {
    writeFileSync(file+'.tmp',JSON.stringify(result,null,2))
    renameSync(file+'.tmp',file)
  }
  save()
  const context = await chromium.launchPersistentContext(profile,{baseURL,headless:true,serviceWorkers:'block'})
  context.on('request',r=>{
    const path=new URL(r.url()).pathname
    if(r.method()==='POST' && path===api+'/discrepancy')result.posts++
    if(r.method()==='GET' && path.startsWith(api+'/trips/') && path.includes('/commands/'))result.lookups++
  })
  const readTasks: Promise<void>[] = []
  function readEndpoint(url:string): Endpoint | null {
    const path=new URL(url).pathname
    if(path==='/api/synthetic/app03/session')return 'session'
    if(path===api+'/trips')return 'queue'
    if(path===api+'/trips/'+trip)return 'report'
    if(path===api+'/case-work')return 'work'
    return null
  }
  async function login(token:string, path:string, tab:string) {
    const page=await context.newPage()
    const reads = new Map<Request, ReadWitness>()
    page.on('request', request => {
      const endpoint = readEndpoint(request.url())
      if (!endpoint || request.method() !== 'GET') return
      const row: ReadWitness = { tab, endpoint, status: null, bodyState: 'pending', body: null, failure: null }
      reads.set(request, row)
      result.reads.push(row)
    })
    page.on('response', response => {
      const row = reads.get(response.request())
      if (row) row.status = response.status()
    })
    // Only a finished original GET is decoded; no extra HTTP call, route
    // interception, retry, or request body/header inspection.
    page.on('requestfinished', request => {
      const row = reads.get(request)
      if (!row) return
      readTasks.push((async () => {
        try {
          const response = await request.response()
          if (!response) { row.bodyState = 'unavailable'; return }
          row.status = response.status()
          if (row.status !== 200) { row.bodyState = 'not_applicable'; return }
          row.body = projectRead(row.endpoint, await response.json(), trip!)
          row.bodyState = 'captured'
        } catch { row.bodyState = 'invalid' }
      })())
    })
    page.on('requestfailed', request => {
      const row = reads.get(request)
      if (!row) return
      const reason = request.failure()?.errorText ?? ''
      row.failure = /^net::ERR_[A-Z0-9_]+$/.test(reason) ? reason : 'TRANSPORT_FAILED'
      row.bodyState = 'unavailable'
    })
    await page.goto('/')
    await page.getByLabel('Mã truy cập DEV').evaluate((input:HTMLInputElement,value)=>{input.value=value},token)
    await page.getByRole('button',{name:'Kết nối',exact:true}).click()
    await expect(page.getByRole('navigation',{name:'Công việc DEV'})).toBeVisible()
    await page.goto(path)
    return page
  }
  const settlement='/work/settlement?trip='+trip
  const recovery=(page:Page)=>page.getByRole('region',{name:'Khôi phục yêu cầu',exact:true})
  const caseRegion=(page:Page)=>page.getByRole('region',{name:'Hồ sơ chênh lệch nộp tiền'})
  async function witness(tab: Page, name: string, checkpoint: string, assertion: () => Promise<void>) {
    let passed = false
    try { await assertion(); passed = true }
    finally {
      try { result.dom.push({ tab: name, checkpoint, passed, ...await captureTripUi(tab, trip!, offer!) }) }
      catch { result.dom.push({ tab: name, checkpoint, passed, error: 'DOM_CAPTURE_FAILED' }) }
      save()
    }
  }
  async function readyToCount(tab:Page, name: string) {
    await witness(tab, name, 'ready', async () => {
      await expect(tab.getByRole('heading',{name:'Đối soát chuyến và nộp tiền',exact:true})).toBeVisible()
      const selector=tripSelector(tab)
      await expect(selector.locator('option[value="'+trip+'"]')).toHaveCount(1)
      if(await selector.inputValue()!==trip)await selector.selectOption(trip!)
      await expect(selector).toHaveValue(trip!)
      await expect(tab.getByText('Mã đề nghị '+offer,{exact:true})).toBeVisible()
      await expect(tab.getByRole('button',{name:'Xác nhận kiểm đếm',exact:true})).toBeEnabled()
    })
  }
  try {
    const page=await login(cashier,settlement,phase==='record'?'cashier-first':'cashier-resume')
    if (phase==='record') {
      // Qualify the first tab before opening the second, without retrying or
      // increasing any assertion budget. Both real tabs must be ready and
      // remain open for the lost-ACK/shared-journal replay.
      await readyToCount(page, 'cashier-first')
      const second=await login(cashier,settlement,'cashier-second')
      await readyToCount(second, 'cashier-second')
      const initial=page.getByRole('button',{name:'Xác nhận kiểm đếm',exact:true})
      await page.getByLabel('Số tiền kiểm đếm (VND)',{exact:true}).fill(tenant==='tenant-a'?'0':'41000')
      await page.getByLabel('Tôi đã kiểm đếm thực tế',{exact:true}).check()
      await page.getByLabel('Bằng chứng kiểm đếm (khi chênh lệch)').fill('W3C-PRODUCT-ORIGINAL-'+tenant)
      await page.getByLabel('Người phụ trách (khi chênh lệch)').selectOption('app05-assignee')
      await page.getByLabel('Hạn xử lý (giờ thiết bị, khi chênh lệch)').fill('2027-12-31T12:00')
      await page.route('**'+api+'/discrepancy',async route=>{
        result.requestJson=route.request().postData()!
        const r=await route.fetch()
        expect(r.status()).toBe(200)
        const body=await r.json()
        expect(body).toMatchObject({status:'APPLIED',outcomeCode:'CASH_HANDOVER_DISCREPANCY_RECORDED',replayed:false})
        result.caseId=body.sourceId;result.outcome=body
        save()
        await route.abort()
      },{times:1})
      await initial.click()
      await expect.poll(()=>result.caseId).not.toBe('')
      const commandId=JSON.parse(result.requestJson).commandId
      await expect(recovery(page)).toContainText(commandId)
      await expect(recovery(page).getByRole('button',{name:'Tra cứu yêu cầu'})).toBeEnabled()
      await expect(recovery(second)).toContainText(commandId)
      result.secondTab=true
      await second.route('**'+api+'/discrepancy',async route=>{
        result.replayJson=route.request().postData()!
        expect(result.replayJson).toBe(result.requestJson)
        const r=await route.fetch()
        expect(r.status()).toBe(200)
        result.replay=await r.json()
        expect(result.replay).toMatchObject({status:'APPLIED',sourceId:result.caseId,replayed:true})
        save()
        await route.abort()
      },{times:1})
      await recovery(second).getByRole('button',{name:'Gửi lại cùng yêu cầu'}).click()
      await expect.poll(()=>result.replay).not.toBeNull()
      await expect(recovery(second).getByRole('button',{name:'Tra cứu yêu cầu'})).toBeEnabled()
      expect(result.posts).toBe(2)
      expect(result.lookups).toBe(0)
    } else {
      await witness(page, 'cashier-resume', 'resumed', async () => {
        await expect(tripSelector(page)).toHaveValue(trip!)
      })
      const previous=JSON.parse(readFileSync(join(directory,'record-'+tenant+'.json'),'utf8'))
      expect(previous.status).toBe('PASS')
      result.caseId=previous.caseId
      result.requestJson=previous.requestJson
      const commandId=JSON.parse(previous.requestJson).commandId
      await expect(recovery(page)).toContainText(commandId)
      const lookup=page.waitForResponse(r=>r.request().method()==='GET' && new URL(r.url()).pathname.endsWith('/'+commandId))
      await recovery(page).getByRole('button',{name:'Tra cứu yêu cầu'}).click()
      const response=await lookup
      expect(response.status()).toBe(200)
      result.lookup=await response.json()
      expect(result.lookup).toMatchObject({status:'APPLIED',sourceId:result.caseId,replayed:true})
      await expect(recovery(page)).toHaveCount(0)
      await expect(caseRegion(page)).toContainText(result.caseId)
      expect(result.posts).toBe(0)
      const workPath='/work/cash-discrepancy-work'
      let parent:string|null=null
      for(const item of [
        {token:assignee,kind:'REPORT',label:'Bổ sung kết quả đối soát'},
        {token:maker,kind:'PROPOSE_RECOUNT',label:'Đề nghị kiểm đếm lại'},
        {token:checker,kind:'APPROVE_RECOUNT',label:'Duyệt đề nghị kiểm đếm lại'}
      ]) {
        const worker=await login(item.token,workPath,item.kind)
        const region=worker.getByRole('region',{name:'CASE '+result.caseId})
        await expect(region).toBeVisible()
        await region.getByLabel('Kết quả và lý do').fill('W3C independent '+item.kind)
        await region.getByLabel('Bằng chứng xử lý').fill('W3C-PRODUCT-'+item.kind+'-'+tenant)
        const posted=worker.waitForResponse(r=>r.request().method()==='POST' && new URL(r.url()).pathname===api+'/case-work/actions')
        await region.getByRole('button',{name:item.label,exact:true}).click()
        const r=await posted
        expect(r.status()).toBe(200)
        const request=r.request().postDataJSON()
        const body=await r.json()
        expect(request).toMatchObject({tripId:trip,caseId:result.caseId,kind:item.kind,parentId:parent})
        expect(body).toMatchObject({status:'APPLIED',code:item.kind,commandId:request.commandId,caseId:result.caseId,replayed:false})
        parent=body.actionId
        result.actions.push({request,response:body})
        save()
        await expect(region).toContainText(parent!)
        await Promise.all(readTasks)
        await worker.close()
      }
      await page.reload()
      await witness(page, 'cashier-resume', 'approved', async () => {
        await expect(tripSelector(page)).toHaveValue(trip!)
        await expect(caseRegion(page)).toContainText(parent!)
        await expect(page.getByRole('button',{name:'Xác nhận kiểm đếm lại',exact:true})).toBeEnabled()
      })
      await page.getByLabel('Số tiền kiểm đếm lại (VND)').fill(tenant==='tenant-a'?'40000':'39999')
      await page.getByLabel('Bằng chứng kiểm đếm lại').fill('W3C-PRODUCT-RECOUNT-'+tenant)
      await page.getByLabel('Tôi đã kiểm đếm lại thực tế',{exact:true}).check()
      const posted=page.waitForResponse(r=>r.request().method()==='POST' && new URL(r.url()).pathname===api+'/recount')
      await page.getByRole('button',{name:'Xác nhận kiểm đếm lại',exact:true}).click()
      const r=await posted
      expect(r.status()).toBe(200)
      const request=r.request().postDataJSON()
      const body=await r.json()
      expect(request).toMatchObject({tripId:trip,offerId:offer,caseId:result.caseId,approvalId:parent,
        expectedOfferedAmount:40000,countedAmount:tenant==='tenant-a'?40000:39999,counted:true,currency:'VND'})
      expect(body).toMatchObject({status:'APPLIED',replayed:false,
        outcomeCode:tenant==='tenant-a'?'CASH_HANDOVER_ACCEPTED':'CASH_HANDOVER_RECOUNT_MISMATCH_RECORDED'})
      result.recount={request,response:body}
      save()
      await expect(page.getByRole('button',{name:'Xác nhận kiểm đếm lại',exact:true})).toHaveCount(0)
      expect(result.posts).toBe(0)
      expect(result.lookups).toBe(1)
    }
    result.status='PASS'
  } finally {
    save()
    try { await Promise.all(readTasks) }
    finally {
      try { await context.close() }
      finally { await Promise.all(readTasks); save() }
    }
  }
})
