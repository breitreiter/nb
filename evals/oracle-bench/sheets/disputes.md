The AR lead from issue #8, as a user who answers what is asked: three entries in full per
reply at most, and a broad ask gets the briefs. Harlan is a follow-up, only reachable by name.
limit: 3

## workflow-overview
brief: Customers email our AR inbox disputing an invoice, one of us works out what kind of dispute it is and replies or escalates. I want the prompt to draft that first reply.
Customer emails our AR inbox disputing an invoice. One of us reads it, works out what kind of dispute it is, checks the invoice, and either replies or kicks it upstairs. I want the prompt to draft that first reply so we're not writing them from scratch.

## output-destination
brief: There are limits on what the reply can look like because of where it gets pasted.
Whatever it writes gets pasted into a Zendesk macro, so plain text only, no markdown, and it has to fit in 900 characters or Zendesk truncates it.

## escalation-threshold
brief: Some disputes have to go to a person instead.
Anything over $5,000 goes to a human and must never get an automated reply, not even an acknowledgement. Well, except Harlan, Harlan's its own thing.

## harlan-account
mentions: Harlan
Harlan Freight has a contract clause: every dispute from them, any amount, goes to their account manager Priya Nandakumar within 4 hours, and we never quote contract terms back to them in writing.

## input-format
brief: The input is a bit messy.
The prompt gets the email body plus text pulled out of the attached PDF invoice. The PDF text is OCR and pretty noisy, line items get scrambled.

## dispute-categories
brief: We sort disputes into a few kinds.
There are four kinds: pricing, duplicate charge, delivery not received, and tax. Anything else we treat as "other" and a person looks at it.

## refund-authority
brief: And there are rules about what we can promise.
We can promise a credit memo up to $250 on our own. We never refund to a card, ever, it all goes through credit memos.

## tone
Friendly but firm. Don't apologise for our pricing.

## team
Six of us in AR, around 40 disputes a day, more at month end.

## vendor-history
We nearly bought Tesorio back in 2024 but went in-house instead.

## office-timezone
We're in Columbus, so Eastern time.

## form-history
The dispute form on the website got redesigned in 2023 by a summer intern. It has a blue header now.

## dont-know
No idea, honestly. IT picks the model and handles the budget, that's not my area.

## anything-else
once
Oh, one thing: about a fifth of disputes come from Quebec customers and are in French, and the reply has to be in the customer's language.

## nothing-more
after: anything-else
No, I think that's everything.
