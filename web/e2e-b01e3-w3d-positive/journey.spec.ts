import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { expect, test, type Page, type Locator, type BrowserContext } from '@playwright/test'
import { auth } from '../e2e-app03-7/return-refund'
import { app, accounting, c3, c4, d3, get, type Preview, type Closure, type ClosureHistory, type Work } from '../e2e-app05-2/fixture'
import { assign, assignSuccessor, transferHeld } from '../e2e-app05-7/browser'

test('W3D positive persistent operational journey', async ({ browser, request }) => {
  const runId=process.env.APP02C1_RUN_ID!, tenant=process.env.B01W3D_TENANT!, mode=process.env.B01W3D_MODE!,
    phase=process.env.B01W3D_PHASE!, trip=process.env.B01W3D_TRIP!, nextTrip=process.env.B01W3D_NEXT_TRIP!,
    delivery=process.env.B01W3D_DELIVERY!, sourceLine=process.env.B01W3D_SOURCE_LINE!,
    aOrder=process.env.B01W3D_A_ORDER!, aLine=process.env.B01W3D_A_LINE!,
    aConfirm=process.env.B01W3D_A_CONFIRM!, aRight=process.env.B01W3D_A_RIGHT!,
    folder=process.env.B01W3D_POSITIVE_DIR!
  expect(['tenant-a','tenant-b']).toContain(tenant)
  expect(['b-only','mixed']).toContain(mode)
  const mixed=mode==='mixed'
  const calls: { path: string; request: unknown; response: any; httpStatus: number }[]=[]
  const reads: Record<string, unknown>={}
  const extras: Record<string, unknown>={}
  const contexts: BrowserContext[]=[]
  const identities: unknown[]=[]
  const actors: Record<string,string>={SOURCE:'c1-dev-sales',RECEIVER:tenant==='tenant-a'?'f05-receiver':'c1-dev-sales',CASHIER:'app03-cashier',ACCOUNTANT:'app03-d4-accountant',RECONCILER:'app03-d4-reconciler',OPS:'app05-tenant-ops',OWNER:'app03-owner'}
  async function save(status:string) {
    await writeFile(join(folder,'browser.json'),JSON.stringify({runId,tenant,mode,phase,trip,nextTrip,delivery,
      sourceLine,aOrder,aLine,aConfirm,aRight,calls,reads,extras,identities,status},null,2))
  }
  async function openRole(role:string,path:string) {
    // Each actor has its own browser storage; the durable DEV host, nonce and DB remain the same.
    const isolated=await browser.newContext({baseURL:process.env.APP02C1_WEB_URL!,serviceWorkers:'block'})
    contexts.push(isolated)
    const page=await isolated.newPage()
    await page.goto('/')
    const responsePromise=page.waitForResponse(r=>new URL(r.url()).pathname==='/api/synthetic/app03/session'&&r.request().method()==='GET')
    await page.getByLabel('Mã truy cập DEV').fill(process.env['APP03_'+role+'_TOKEN']!)
    await page.getByRole('button',{name:'Kết nối',exact:true}).click()
    const response=await responsePromise
    expect(response.status()).toBe(200)
    const identity=await response.json()
    expect(identity).toMatchObject({tenantId:tenant,actorId:actors[role],sessionId:runId})
    const permissions={sales:identity.sales===true,warehouse:identity.warehouse===true,
      cashier:identity.handoffRoles?.includes('cashier')===true,
      accountant:identity.accountingRoles?.includes('accountant')===true,
      reconciler:identity.accountingRoles?.includes('reconciler')===true,
      tripClose:identity.tripClose===true,owner:identity.owner===true}
    const required:Record<string,keyof typeof permissions>={SOURCE:'sales',RECEIVER:'warehouse',CASHIER:'cashier',
      ACCOUNTANT:'accountant',RECONCILER:'reconciler',OPS:'tripClose',OWNER:'owner'}
    expect(permissions[required[role]],'live role '+role).toBe(true)
    await expect(page.getByText(tenant+' · '+actors[role],{exact:true})).toBeVisible()
    await expect(page.getByRole('navigation',{name:'Công việc DEV'})).toBeVisible()
    await page.goto('/work/'+path)
    await expect(page.getByText(tenant+' · '+actors[role],{exact:true})).toBeVisible()
    const requested=new URL('/work/'+path,process.env.APP02C1_WEB_URL!)
    await expect(page).toHaveURL(url=>url.pathname===requested.pathname&&
      [...requested.searchParams].every(([key,value])=>url.searchParams.get(key)===value))
    identities.push({role,actorId:identity.actorId,tenantId:identity.tenantId,sessionId:identity.sessionId,
      businessDate:identity.businessDate,route:requested.pathname,permissions})
    await save('INCOMPLETE')
    return page
  }
  async function command(page:Page,path:string,label:string,scope:Page|Locator=page) {
    const [response]=await Promise.all([
      page.waitForResponse(r=>r.url().endsWith(path)&&r.request().method()==='POST',{timeout:20_000}),
      scope.getByRole('button',{name:label,exact:true}).click(),
    ])
    const body=await response.json()
    calls.push({path,request:response.request().postDataJSON(),response:body,httpStatus:response.status()})
    await save('INCOMPLETE')
    expect(response.status(),path).toBe(200)
    return body
  }
  const preview=(t:string)=>get<Preview>(request,app+'/'+t)
  const history=(t:string)=>get<ClosureHistory>(request,app+'/'+t+'/closure')
  async function finance(del:string,line:string) {
    const page=await openRole('ACCOUNTANT','finance?delivery='+del+'&source='+line)
    await expect(page.locator('li[data-delivery="'+del+'"]').getByRole('button')).toHaveAttribute('aria-pressed','true')
    for(const [suffix,label,status] of [['receive','Tiếp nhận nguồn','RECEIVED'],['post','Ghi sổ nguồn','POSTED']]){
      expect(await command(page,accounting+'/'+del+'/'+suffix,label)).toMatchObject({sourceLineId:line,status})
    }
  }
  async function close(t:string,del:string,line:string,day:string,remaining:boolean) {
    const financePage=await openRole('RECONCILER','finance')
    await financePage.getByLabel('Từ (gồm)').fill(day+'T00:00:00+07:00')
    await financePage.getByLabel('Cutoff (loại trừ)').fill(day+'T10:00:00+07:00')
    await financePage.getByLabel('Đối soát tính đến').fill(day+'T10:00:00+07:00')
    const report=await command(financePage,accounting+'/reconcile','Chạy đối soát')
    expect(report.report.status).toBe('RECONCILED_OK')
    expect(report.lines).toEqual([expect.objectContaining({sourceLineId:line,deliveryId:del,status:'RECONCILED_OK'})])
    const path=app+'/'+t
    const ops=await openRole('OPS','trip-close?trip='+t)
    let ready=await preview(t)
    if(remaining) {
      expect(ready).toMatchObject({state:'NEEDS_ASSIGNMENT',canClose:false,aLines:[expect.objectContaining({orderLineId:aLine,remaining:3,held:3})]})
      expect(ready.work).toEqual([expect.objectContaining({sourceKind:'A_REMAINDER',sourceId:aLine})])
      extras.followUpId=await assign(ops,t,ready.work[0],'Xếp chuyến kế nhiệm 3 EA')
      ready=await preview(t)
      expect(ready.state).toBe('READY_WITH_WORK')
    } else expect(ready).toMatchObject({state:'READY',work:[]})
    expect(ready.canClose).toBe(true)
    reads.ready=ready
    await ops.getByRole('button',{name:'Đóng chuyến',exact:true}).press('Enter')
    const closure:Closure=await command(ops,path+'/close','Xác nhận đóng chuyến',ops.getByRole('dialog',{name:'Xác nhận đóng chuyến'}))
    expect(closure).toMatchObject({tripId:t,status:remaining?'CLOSED_WITH_OPEN_CASES':'CLOSED',openWorkCount:remaining?1:0})
    const original=calls[calls.length-1]
    const replay=await request.post(path+'/close',{headers:auth('OPS'),data:original.request as object})
    expect(replay.status()).toBe(200)
    expect(await replay.json()).toEqual(closure)
    reads.closure=await history(t)
    expect(reads.closure).toEqual({closure,currentOpenWorkCount:remaining?1:0})
    reads.owner=await get(request,'/api/synthetic/app03/owner-overview','OWNER')
    expect(reads.owner).toMatchObject({tenantId:tenant})
  }
  await save('INCOMPLETE')
  try {
  if(phase==='day1-settle') {
    const sales=await openRole('SOURCE','settlement?trip='+trip)
    await sales.getByLabel('Số tiền đề nghị nộp').fill('40000')
    expect(await command(sales,d3+'/offer','Gửi đề nghị nộp tiền')).toMatchObject({status:'APPLIED'})
    const cashier=await openRole('CASHIER','settlement?trip='+trip)
    await expect(cashier.getByRole('combobox',{name:'Chuyến',exact:true})).toHaveValue(trip)
    await cashier.getByLabel('Số tiền kiểm đếm (VND)',{exact:true}).fill('40000')
    await cashier.getByLabel('Tôi đã kiểm đếm thực tế',{exact:true}).check()
    expect(await command(cashier,d3+'/accept','Xác nhận kiểm đếm')).toMatchObject({status:'APPLIED',outcomeCode:'CASH_HANDOVER_ACCEPTED'})
    const warehouse=await openRole('RECEIVER','settlement?trip='+trip)
    expect(await command(warehouse,d3+'/unload','Trả hàng tồn xe')).toMatchObject({status:'APPLIED',outcomeCode:'TRIP_REMAINDER_UNLOADED'})
    const original=calls[calls.length-1]
    const replay=await request.post(d3+'/unload',{headers:auth('RECEIVER'),data:original.request as object})
    expect(await replay.json()).toMatchObject({status:'APPLIED',sourceId:original.response.sourceId,replayed:true})
    reads.settled=await get(request,d3+'/trips/'+trip,'SOURCE')
    expect(reads.settled).toMatchObject({tripStatus:'RECONCILING',custody:0,fund:40000,tripQty:0,bQuota:0,aHold:mixed?3:0})
    await finance(delivery,sourceLine)
  } else if(phase==='day1-close') await close(trip,delivery,sourceLine,'2026-11-23',mixed)
  else if(phase==='nextday-read') {
    reads.original=await history(trip)
    expect(reads.original).toMatchObject({closure:{tripId:trip,status:'CLOSED'},currentOpenWorkCount:0})
    reads.next=await preview(nextTrip)
    expect(reads.next).toMatchObject({canClose:false})
  } else if(phase==='day2-deliver'&&mixed) {
    const path=app+'/'+trip+'/a-remainders/'+aLine
    const scope=await get<any>(request,path+'/successors')
    expect(scope).toMatchObject({confirmSourceId:aConfirm,rights:[expect.objectContaining({rightId:aRight,held:3,returned:3})]})
    const ops=await openRole('OPS','trip-close?trip='+trip)
    const binding=await assignSuccessor(ops,trip,aLine,nextTrip,3)
    const transfer=await transferHeld(ops,trip,aLine,binding,aRight,3)
    expect(transfer).toMatchObject({quantity:3,returned:3})
    extras.binding=binding
    extras.successorRight=transfer.successorRightId
    const kho=await openRole('RECEIVER','load?trip='+nextTrip+'&order='+aOrder)
    const panel=kho.getByRole('region',{name:'Lập đợt nạp'})
    await panel.getByRole('checkbox',{name:'Xác nhận xe không có tồn đầu SKU này'}).check()
    expect(await command(kho,c3+'/open-a-vehicle','Chuẩn bị tồn xe 0/0',panel)).toMatchObject({status:'APPLIED',outcomeCode:'A_VEHICLE_OPENED'})
    await kho.getByLabel('Số lượng nạp dòng 1').fill('3')
    expect(await command(kho,c3+'/load','Nạp hàng')).toMatchObject({status:'APPLIED'})
    const sales=await openRole('SOURCE','delivery?trip='+nextTrip)
    await sales.getByLabel(/Số lượng đã giao dòng/).fill('3')
    expect(await command(sales,c4+'/deliver','Xác nhận đã giao')).toMatchObject({status:'APPLIED'})
    const warehouse=await openRole('RECEIVER','settlement?trip='+nextTrip)
    expect(await command(warehouse,d3+'/unload','Bàn giao để đối soát')).toMatchObject({status:'APPLIED'})
    const work=(await preview(nextTrip)).work.filter((row:Work)=>row.sourceKind==='D4_RECONCILIATION')
    expect(work).toHaveLength(1)
    extras.successorDelivery=work[0].relatedId!
    extras.successorLine=work[0].sourceId
    await finance(work[0].relatedId!,work[0].sourceId)
    reads.original=await history(trip)
    expect(reads.original).toMatchObject({closure:{tripId:trip,status:'CLOSED_WITH_OPEN_CASES'},currentOpenWorkCount:0})
  } else if(phase==='day2-close'&&mixed) await close(nextTrip,delivery,sourceLine,'2026-11-24',false)
  else throw new Error('Unexpected W3D positive phase')
  await save('PASS')
  } finally {
    for(const isolated of contexts) await isolated.close()
  }
})
